#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#undef GetCurrentTime
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.ApplicationModel.Activation.h>
#include <winrt/Windows.ApplicationModel.AppService.h>
#include <winrt/Windows.ApplicationModel.Background.h>
#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Data.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Interop.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Microsoft.Gaming.XboxGameBar.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <utility>

using namespace winrt;
using namespace Windows::ApplicationModel;
using namespace Windows::ApplicationModel::Activation;
using namespace Windows::ApplicationModel::AppService;
using namespace Windows::ApplicationModel::Background;
using namespace Windows::Data::Json;
using namespace Windows::Foundation;
using namespace Windows::UI;
using namespace Windows::UI::Core;
using namespace Windows::UI::Xaml;
using Windows::UI::Xaml::Automation::AutomationProperties;
using namespace Windows::UI::Xaml::Controls;
using namespace Windows::UI::Xaml::Input;
using namespace Windows::UI::Xaml::Media;
using namespace Microsoft::Gaming::XboxGameBar;
using namespace std::chrono_literals;

#include "Panel.h"

struct App : ApplicationT<App, Markup::IXamlMetadataProvider>
{
    Markup::IXamlMetadataProvider provider = get_activation_factory(L"Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider")
        .ActivateInstance<Markup::IXamlMetadataProvider>();
    std::mutex targetLock;
    PanelTarget target;

    App()
    {
        Suspending([this](auto const&, auto const&) { CurrentTarget().Post(&WidgetPanel::Disconnect); });
        Resuming([this](auto const&, auto const&) { CurrentTarget().Post(&WidgetPanel::UpdateVisibility); });
    }

    Markup::IXamlType GetXamlType(Interop::TypeName const& type) { return provider.GetXamlType(type); }
    Markup::IXamlType GetXamlType(hstring const& name) { return provider.GetXamlType(name); }
    com_array<Markup::XmlnsDefinition> GetXmlnsDefinitions() { return provider.GetXmlnsDefinitions(); }

    PanelTarget CurrentTarget()
    {
        std::scoped_lock lock(targetLock);
        return target;
    }

    void OnActivated(IActivatedEventArgs const& args)
    {
        if (args.Kind() != ActivationKind::Protocol) return;
        auto protocol = args.try_as<IProtocolActivatedEventArgs>();
        if (!protocol || protocol.Uri().SchemeName() != L"ms-gamebarwidget") return;
        auto activation = args.try_as<XboxGameBarWidgetActivatedEventArgs>();
        if (!activation || activation.AppExtensionId() != L"UXTU") return;
        if (!activation.IsLaunchActivation())
        {
            CurrentTarget().Post(&WidgetPanel::UpdateVisibility);
            return;
        }

        auto window = Window::Current();
        Frame frame;
        window.Content(frame);
        auto panel = std::make_shared<WidgetPanel>();
        panel->widget = XboxGameBarWidget(activation, window.CoreWindow(), frame);
        panel->Initialise(panel->widget.RequestedTheme(), Windows::Storage::ApplicationData::Current().LocalSettings().Values());
        frame.Content(panel->page);
        auto view = panel->Target();
        PanelTarget previous;
        {
            std::scoped_lock lock(targetLock);
            previous = std::exchange(target, view);
        }
        previous.Post(&WidgetPanel::Close);
        panel->widget.VisibleChanged([view](auto const&, auto const&) { view.Post(&WidgetPanel::UpdateVisibility); });
        panel->widget.RequestedThemeChanged([view](auto const&, auto const&) { view.Post(&WidgetPanel::UpdateTheme); });
        window.Closed([app = get_weak(), panel](auto const&, auto const&) mutable
        {
            if (!panel) return;
            if (auto owner = app.get())
            {
                std::scoped_lock lock(owner->targetLock);
                auto& current = owner->target;
                if (!current.panel.owner_before(panel) && !panel.owner_before(current.panel)) current = {};
            }
            panel->Close();
            panel.reset();
        });
        window.Activate();
        view.Post(&WidgetPanel::Refresh);
    }

    void OnBackgroundActivated(IBackgroundActivatedEventArgs const& args)
    {
        auto task = args.TaskInstance();
        auto details = task.TriggerDetails().try_as<AppServiceTriggerDetails>();
        if (!details || details.Name() != L"UXTU.Gamebar" ||
            details.CallerPackageFamilyName() != Package::Current().Id().FamilyName()) return;
        auto view = CurrentTarget();
        auto service = std::make_shared<PanelService>();
        auto closed = [view, weak = std::weak_ptr(service)](auto const&, auto const&)
        {
            if (auto current = weak.lock())
            {
                current->closed = true;
                view.Post([current](WidgetPanel& panel)
                {
                    if (panel.service == current) panel.Failed();
                });
            }
        };
        try
        {
            service->deferral = task.GetDeferral();
            service->connection = details.AppServiceConnection();
            task.Canceled(closed);
            service->connection.ServiceClosed(closed);
            service->connection.RequestReceived([view, weak = std::weak_ptr(service)](auto const&, AppServiceRequestReceivedEventArgs const& args)
            {
                AppServiceDeferral deferral{ nullptr };
                try
                {
                    deferral = args.GetDeferral();
                    auto request = args.Request();
                    if (unbox_value_or<bool>(request.Message().TryLookup(L"SelectionChanged"), false))
                    {
                        view.Post([weak](WidgetPanel& panel)
                        {
                            if (panel.service && panel.service == weak.lock()) panel.RefreshSelection();
                        });
                    }
                    auto reply = request.SendResponseAsync(Collections::ValueSet{});
                    reply.Completed([deferral](auto const&, AsyncStatus)
                    {
                        try { deferral.Complete(); }
                        catch (hresult_error const&) {}
                    });
                }
                catch (hresult_error const&)
                {
                    try { if (deferral) deferral.Complete(); }
                    catch (hresult_error const&) {}
                }
            });
            view.Post([service](WidgetPanel& panel) { panel.Attach(service); });
        }
        catch (hresult_error const&)
        {
            view.Post([](WidgetPanel& panel) { if (panel.connecting) panel.Failed(); });
        }
    }
};

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    try
    {
        init_apartment(apartment_type::multi_threaded);
        Application::Start([](auto const&) { make<App>(); });
        uninit_apartment();
        return 0;
    }
    catch (...)
    {
        return to_hresult().value;
    }
}
