struct WidgetPanel;

struct PanelTarget
{
    CoreDispatcher dispatcher{ nullptr };
    std::weak_ptr<WidgetPanel> panel;

    template<typename F> void Post(F action) const;
};

struct PanelService
{
    AppServiceConnection connection{ nullptr };
    BackgroundTaskDeferral deferral{ nullptr };
    std::atomic_bool closed{};

    ~PanelService()
    {
        try { if (connection) connection.Close(); }
        catch (hresult_error const&) {}
        try { if (deferral) deferral.Complete(); }
        catch (hresult_error const&) {}
    }
};

struct WidgetPanel : std::enable_shared_from_this<WidgetPanel>
{
    Page page;
    XboxGameBarWidget widget{ nullptr };
    std::shared_ptr<PanelService> service;
    bool closed = false;
    bool connecting = false;
    bool busy = false;
    bool checkingSelection = false;
    bool selectionPending = false;
    bool setting = false;
    bool refreshPending = false;
    hstring settingError;
    hstring queuedPreset;
    int queuedTab = -1;
    int selected = 0;
    uint64_t generation = 0;
    Grid root;
    Grid controls;
    Button launch;
    bool installed = true;
    bool openPending = false;
    Grid toolbar;
    Grid navigation;
    ScrollViewer scroll;
    StackPanel scrollContent;
    StackPanel body;
    StackPanel selector;
    Grid footer;
    TextBlock status;
    ProgressBar progress;
    ProgressBar connectionProgress;
    Button refresh;
    std::array<Button, 3> tabs;
    std::array<Border, 3> indicators;
    std::array<hstring, 3> names{ L"Main", L"Custom", L"Adaptive" };
    Collections::IPropertySet cache{ nullptr };
    Style accentButton{ nullptr };
    Markup::IXamlType numberType{ nullptr };
    Markup::IXamlType expanderType{ nullptr };
    hstring preset;
    hstring activePremade;
    JsonObject edits;
    std::map<hstring, FrameworkElement> rows;
    std::map<hstring, Control> inputs;
    std::map<hstring, hstring> dependencies;
    std::map<hstring, ContentControl> sections;
    std::map<hstring, hstring> pending;
    DispatcherTimer delay;
    DispatcherTimer timeout;
    hstring openLabel;
    hstring installLabel;

    struct Language
    {
        wchar_t const* culture;
        wchar_t const* main;
        wchar_t const* custom;
        wchar_t const* adaptive;
        wchar_t const* refresh;
        wchar_t const* open;
        wchar_t const* install;
    };

    static Language const& InitialLanguage(hstring const& saved)
    {
        static constexpr Language languages[]{
#include "WidgetLanguages.h"
        };
        wchar_t locale[LOCALE_NAME_MAX_LENGTH]{};
        if (saved.empty()) GetUserDefaultLocaleName(locale, LOCALE_NAME_MAX_LENGTH);
        std::wstring_view culture = saved.empty() ? locale : saved.c_str();
        auto prefix = culture.substr(0, culture.find(L'-'));
        Language const* fallback = nullptr;
        Language const* related = nullptr;
        for (auto const& language : languages)
        {
            std::wstring_view name = language.culture;
            if (culture == name) return language;
            if (name == L"en-GB") fallback = &language;
            if (prefix == name.substr(0, name.find(L'-')) && !related) related = &language;
        }
        return related ? *related : fallback ? *fallback : languages[0];
    }

    void SetLanguage(hstring const& culture)
    {
        page.Language(culture);
        page.FlowDirection(culture == L"ar-SA" ? FlowDirection::RightToLeft : FlowDirection::LeftToRight);
    }

    PanelTarget Target() { return { page.Dispatcher(), weak_from_this() }; }

    template<typename F> auto Handle(F handler)
    {
        return [weak = weak_from_this(), handler = std::move(handler)](auto const& sender, auto const& args) mutable
        {
            if (auto panel = weak.lock(); panel && !panel->closed)
            {
                try { handler(*panel, sender, args); }
                catch (hresult_error const&) { panel->Failed(); }
            }
        };
    }

    void UpdateVisibility()
    {
        if (!widget.Visible()) Disconnect();
        else if (!edits.Size() || !service) Refresh();
    }

    void UpdateTheme()
    {
        page.RequestedTheme(widget.RequestedTheme());
    }

    void Close()
    {
        closed = true;
        widget = nullptr;
        Disconnect();
    }

    void Disconnect()
    {
        ++generation;
        connecting = busy = updating = checkingSelection = selectionPending = false;
        setting = refreshPending = openPending = false;
        settingError.clear();
        queuedPreset.clear();
        queuedTab = -1;
        service.reset();
        pending.clear();
        try
        {
            timeout.Stop();
            delay.Stop();
            if (!closed)
            {
                Progress(false);
                controls.Visibility(Visibility::Collapsed);
                launch.Visibility(Visibility::Collapsed);
            }
        }
        catch (hresult_error const&) {}
    }

    void Failed()
    {
        Disconnect();
        try { if (!closed) ShowLauncher(); }
        catch (hresult_error const&) {}
    }

    void ShowLauncher()
    {
        delay.Stop();
        busy = setting = updating = checkingSelection = refreshPending = false;
        selected = 0;
        edits = JsonObject();
        preset.clear();
        Clear();
        Highlight();
        pending.clear();
        settingError.clear();
        queuedPreset.clear();
        queuedTab = -1;
        Progress(false);
        controls.Visibility(Visibility::Collapsed);
        auto const& label = installed ? openLabel : installLabel;
        launch.Content(Label(label));
        AutomationProperties::SetName(launch, label);
        launch.IsEnabled(true);
        launch.Visibility(Visibility::Visible);
        launch.Focus(FocusState::Programmatic);
    }

    void Launch()
    {
        if (busy || connecting) return;
        if (!installed)
        {
            widget.LaunchUriAsync(Uri(L"https://github.com/JamesCJ60/Universal-x86-Tuning-Utility/releases/latest"));
            return;
        }
        launch.IsEnabled(false);
        if (service) Send(L"Open");
        else
        {
            openPending = true;
            Connect();
        }
    }

    void Progress(bool running)
    {
        if (!running)
        {
            bool connected = service != nullptr;
            scroll.IsEnabled(connected);
            selector.IsHitTestVisible(connected);
            footer.IsHitTestVisible(connected);
        }
        bool showPanel = controls.Visibility() == Visibility::Visible;
        progress.Visibility(running && showPanel ? Visibility::Visible : Visibility::Collapsed);
        progress.IsIndeterminate(running && showPanel);
        connectionProgress.Visibility(running && !showPanel ? Visibility::Visible : Visibility::Collapsed);
        connectionProgress.IsIndeterminate(running && !showPanel);
    }

    void Notify(hstring const& text, bool error)
    {
        status.Visibility(text.empty() ? Visibility::Collapsed : Visibility::Visible);
        status.Text(text);
        status.Style(error ? PanelStyle(L"Error") : nullptr);
        if (!text.empty() && status.Parent() == scrollContent)
            scroll.ChangeView(nullptr, box_value(0.0).as<IReference<double>>(), nullptr, true);
    }

    void FitStatus()
    {
        if (status.Visibility() == Visibility::Collapsed) return;
        bool pinned = status.Parent() == toolbar;
        double available = scroll.ActualHeight() - (pinned ? 0 : status.DesiredSize().Height);
        if (pinned == (available >= 96)) return;
        if (pinned)
        {
            toolbar.Children().RemoveAtEnd();
            scrollContent.Children().InsertAt(0, status);
            scroll.ChangeView(nullptr, box_value(0.0).as<IReference<double>>(), nullptr, true);
        }
        else
        {
            scrollContent.Children().RemoveAt(0);
            toolbar.Children().Append(status);
        }
    }

    void FitChoiceLists()
    {
        if (navigation.ActualWidth() <= 0 || controls.ActualHeight() <= 0) return;
        auto itemType = xaml_typename<ComboBoxItem>();
        Style items(itemType);
        items.BasedOn(Application::Current().Resources().TryLookup(box_value(itemType)).try_as<Style>());
        Setter width;
        width.Property(FrameworkElement::MaxWidthProperty());
        width.Value(box_value(navigation.ActualWidth()));
        items.Setters().Append(width);
        for (auto const& [id, field] : inputs)
        {
            if (auto combo = field.try_as<ComboBox>())
            {
                combo.MaxDropDownHeight(std::min(504.0, controls.ActualHeight()));
                combo.ItemContainerStyle(items);
            }
        }
    }

    void Attach(std::shared_ptr<PanelService> const& incoming)
    {
        if (!connecting || incoming->closed) return;
        timeout.Stop();
        service = incoming;
        connecting = false;
        if (std::exchange(openPending, false)) Send(L"Open");
        else Refresh();
    }

    void Connect()
    {
        auto ticket = ++generation;
        connecting = true;
        Progress(true);
        try
        {
            timeout.Interval(8s);
            timeout.Start();
            auto operation = FullTrustProcessLauncher::LaunchFullTrustProcessForCurrentAppAsync();
            operation.Completed([view = Target(), ticket](auto const&, AsyncStatus result)
            {
                if (result == AsyncStatus::Completed) return;
                view.Post([ticket](WidgetPanel& panel)
                {
                    if (panel.generation == ticket && panel.connecting) panel.Failed();
                });
            });
        }
        catch (hresult_error const&) { Failed(); }
    }

    void Refresh()
    {
        if (closed || busy || connecting || !pending.empty()) return;
        if (!service) Connect();
        else Send(L"Read");
    }

    void RefreshSelection()
    {
        if (!service) return;
        selectionPending = busy || checkingSelection || !pending.empty();
        if (!selectionPending) Send(launch.Visibility() == Visibility::Visible ? L"Read" : L"Selection");
    }

    void SelectPremade(hstring const& id)
    {
        if (activePremade == id) return;
        for (auto const& [key, field] : inputs)
        {
            if (key != activePremade && key != id) continue;
            if (auto tile = field.try_as<Primitives::ToggleButton>()) tile.IsChecked(key == id);
        }
        activePremade = id;
    }

    void Change(int index)
    {
        if (setting || !pending.empty())
        {
            queuedTab = index == selected ? -1 : index;
            return;
        }
        if (busy || connecting || selected == index) return;
        tabs[index].Focus(FocusState::Keyboard);
        selected = index;
        edits = JsonObject();
        preset.clear();
        Clear();
        Highlight();
        scroll.ChangeView(nullptr, box_value(0.0).as<IReference<double>>(), nullptr, true);
        Refresh();
    }

    void SyncIntelOffsets()
    {
        if (!inputs.contains(L"IntelVoltage")) return;
        bool core = false;
        bool ring = false;
        for (auto const& [id, input] : inputs)
        {
            auto key = std::wstring_view(id);
            if (!key.starts_with(L"Vf") || !key.ends_with(L"Enabled")) continue;
            if (!input.as<CheckBox>().IsChecked().Value()) continue;
            if (key.starts_with(L"VfCore")) core = true;
            if (key.starts_with(L"VfRing")) ring = true;
        }
        if (rows.contains(L"CoreOffset")) rows.at(L"CoreOffset").Visibility(core ? Visibility::Collapsed : Visibility::Visible);
        if (rows.contains(L"CacheOffset")) rows.at(L"CacheOffset").Visibility(ring ? Visibility::Collapsed : Visibility::Visible);
    }

    void Set(hstring const& id, hstring const& value)
    {
        if (!service && selected == 0) return;
        if (selected != 0)
        {
            edits.SetNamedValue(id, JsonValue::CreateStringValue(value));
            if (auto section = sections.find(id); section != sections.end())
            {
                section->second.Content().as<Control>().IsEnabled(value == L"true");
                expanderType.GetMember(L"IsExpanded").SetValue(section->second, box_value(value == L"true"));
            }
            VisibilityFor(id, value == L"true");
            if (std::wstring_view(id).starts_with(L"Vf") && std::wstring_view(id).ends_with(L"Enabled")) SyncIntelOffsets();
        }
        else
        {
            pending[id] = value;
            delay.Stop();
            delay.Start();
        }
    }

    void Flush()
    {
        delay.Stop();
        if (busy || pending.empty()) return;
        auto [id, value] = *pending.begin();
        pending.erase(id);
        Send(L"Set", id, value);
    }

    void Send(hstring action, hstring id = {}, hstring value = {})
    {
        if (selected == 0 && action == L"Select" && (setting || !pending.empty()))
        {
            queuedPreset = id;
            return;
        }
        if (busy || !service || (action != L"Set" && !pending.empty())) return;
        auto ticket = ++generation;
        checkingSelection = action == L"Selection";
        busy = !checkingSelection;
        setting = action == L"Set";
        if (busy)
        {
            if (!setting) scroll.IsEnabled(false);
            selector.IsHitTestVisible(false);
            footer.IsHitTestVisible(false);
            Progress(!setting);
            Notify(L"", false);
        }
        try
        {
            JsonObject request;
            request.SetNamedValue(L"Tab", JsonValue::CreateStringValue(names[checkingSelection ? 0 : selected]));
            request.SetNamedValue(L"Action", JsonValue::CreateStringValue(action));
            if (action == L"Apply" || action == L"Save" || action == L"Start")
            {
                id = preset;
                request.SetNamedValue(L"Changes", edits);
            }
            if (!id.empty() || action == L"Select") request.SetNamedValue(L"Id", JsonValue::CreateStringValue(id));
            if (setting) request.SetNamedValue(L"Value", JsonValue::CreateStringValue(value));
            Collections::ValueSet data;
            data.Insert(L"Request", box_value(request.Stringify()));
            timeout.Interval(50s);
            timeout.Start();
            auto operation = service->connection.SendMessageAsync(data);
            operation.Completed([view = Target(), ticket, action, id](auto const& result, AsyncStatus status)
            {
                view.Post([result, status, ticket, action, id](WidgetPanel& panel)
                {
                    if (ticket != panel.generation) return;
                    if (status != AsyncStatus::Completed) panel.Failed();
                    else panel.Receive(result.GetResults(), action, id);
                });
            });
        }
        catch (hresult_error const&) { Failed(); }
    }

    void Receive(AppServiceResponse const& reply, hstring const& action, hstring const& id)
    {
        timeout.Stop();
        JsonObject state{ nullptr };
        if (!reply || reply.Status() != AppServiceResponseStatus::Success ||
            !JsonObject::TryParse(unbox_value_or<hstring>(reply.Message().TryLookup(L"Response"), L""), state))
        {
            Failed();
            return;
        }
        if (state.HasKey(L"Installed"))
        {
            installed = state.GetNamedBoolean(L"Installed");
            ShowLauncher();
            if (std::exchange(selectionPending, false)) Refresh();
            return;
        }
        if (action == L"Selection")
        {
            if (selected == 0) SelectPremade(state.GetNamedString(L"Premade", L""));
        }
        else
        {
            installed = true;
            bool show = controls.Visibility() != Visibility::Visible;
            launch.Visibility(Visibility::Collapsed);
            controls.Visibility(Visibility::Visible);
            Progress(false);
            bool quick = action == L"Set";
            bool error = state.GetNamedBoolean(L"Error", false);
            auto message = state.GetNamedString(L"Message", L"");
            if (quick && !pending.empty())
            {
                if (error) settingError = message;
                if (error || !pending.contains(id)) refreshPending = true;
            }
            else
            {
                if (quick && refreshPending && !error && (id == L"overlayScale" || id == L"overlayOpacity"))
                {
                    busy = setting = refreshPending = false;
                    Send(L"Read");
                    return;
                }
                if (!quick && (!error || PresetChanged(state))) edits = JsonObject();
                if (quick && !refreshPending && !error && inputs.contains(id)) Sync(state, id);
                else if (!error || edits.Size() == 0) Render(state, action, id);
                if (!settingError.empty()) Notify(settingError, true);
                else Notify(message, error);
                if (error || !settingError.empty())
                {
                    queuedTab = -1;
                    queuedPreset.clear();
                }
                refreshPending = false;
                settingError.clear();
            }
            if (show) tabs[selected].Focus(FocusState::Programmatic);
        }
        busy = setting = checkingSelection = false;
        if (!pending.empty() && !delay.IsEnabled()) Flush();
        else if (pending.empty() && !queuedPreset.empty()) Send(L"Select", std::exchange(queuedPreset, hstring{}));
        else if (pending.empty() && queuedTab >= 0 && queuedTab != selected) Change(std::exchange(queuedTab, -1));
        else if (selectionPending && pending.empty()) RefreshSelection();
    }

    bool PresetChanged(JsonObject const& state) const
    {
        for (auto const& entry : state.GetNamedArray(L"Controls"))
        {
            auto item = entry.GetObject();
            if (item.GetNamedString(L"Id") == L"Preset") return item.GetNamedString(L"Value", L"") != preset;
        }
        return false;
    }

    bool updating = false;

    void LoadStyles()
    {
        page.Resources(Markup::XamlReader::Load(LR"(
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Style x:Key="Surface" TargetType="Grid">
                    <Setter Property="Background" Value="{ThemeResource SolidBackgroundFillColorBaseBrush}"/>
                </Style>
                <Style x:Key="Card" TargetType="Border">
                    <Setter Property="Background" Value="{ThemeResource CardBackgroundFillColorDefaultBrush}"/>
                    <Setter Property="BorderBrush" Value="{ThemeResource CardStrokeColorDefaultBrush}"/>
                    <Setter Property="BorderThickness" Value="1"/>
                    <Setter Property="CornerRadius" Value="8"/>
                    <Setter Property="Padding" Value="12,8"/>
                </Style>
                <Style x:Key="Indicator" TargetType="Border">
                    <Setter Property="Background" Value="{ThemeResource AccentFillColorDefaultBrush}"/>
                    <Setter Property="CornerRadius" Value="2"/>
                    <Setter Property="Height" Value="3"/>
                    <Setter Property="VerticalAlignment" Value="Bottom"/>
                    <Setter Property="HorizontalAlignment" Value="Center"/>
                    <Setter Property="IsHitTestVisible" Value="False"/>
                </Style>
                <Style x:Key="SecondaryText" TargetType="TextBlock">
                    <Setter Property="Foreground" Value="{ThemeResource TextFillColorSecondaryBrush}"/>
                </Style>
                <Style x:Key="Reading" TargetType="TextBlock">
                    <Setter Property="Foreground" Value="{ThemeResource AccentTextFillColorPrimaryBrush}"/>
                    <Setter Property="FontWeight" Value="SemiBold"/>
                </Style>
                <Style x:Key="Error" TargetType="TextBlock">
                    <Setter Property="Foreground" Value="{ThemeResource SystemFillColorCriticalBrush}"/>
                </Style>
                <DataTemplate x:Key="ChoiceText">
                    <TextBlock Text="{Binding}" TextWrapping="Wrap" VerticalAlignment="Center"/>
                </DataTemplate>
                <DataTemplate x:Key="PresetText">
                    <TextBlock Text="{Binding}" ToolTipService.ToolTip="{Binding}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                </DataTemplate>
            </ResourceDictionary>)").as<ResourceDictionary>());
        auto application = Application::Current();
        auto dictionaries = application.Resources().MergedDictionaries();
        if (!dictionaries.Size())
        {
            auto resources = get_activation_factory(L"Microsoft.UI.Xaml.Controls.XamlControlsResources");
            dictionaries.Append(resources.ActivateInstance<ResourceDictionary>());
        }
        accentButton = application.Resources().TryLookup(box_value(L"AccentButtonStyle")).try_as<Style>();
        auto metadata = application.as<Markup::IXamlMetadataProvider>();
        numberType = metadata.GetXamlType(L"Microsoft.UI.Xaml.Controls.NumberBox");
        expanderType = metadata.GetXamlType(L"Microsoft.UI.Xaml.Controls.Expander");
        root.Style(PanelStyle(L"Surface"));
    }

    Style PanelStyle(hstring const& name) const
    {
        return page.Resources().Lookup(box_value(name)).as<Style>();
    }

    static TextBlock Label(hstring const& text, double size = 14)
    {
        TextBlock label;
        label.Text(text);
        label.TextWrapping(TextWrapping::Wrap);
        label.FontSize(size);
        label.VerticalAlignment(VerticalAlignment::Center);
        return label;
    }

    static TextBlock Caption(hstring const& label)
    {
        auto caption = Label(label, 13);
        caption.FontWeight(Text::FontWeights::SemiBold());
        return caption;
    }

    static FontIcon Icon(hstring const& glyph, double size = 20)
    {
        FontIcon icon;
        icon.FontFamily(FontFamily(L"ms-appx:///GameBar/FluentSystemIcons-Regular.ttf#FluentSystemIcons-Regular"));
        icon.FontSize(size);
        icon.Glyph(glyph);
        return icon;
    }

    static void Column(Grid const& grid, FrameworkElement const& child, bool flexible = true)
    {
        ColumnDefinition column;
        column.Width(GridLength{ 1, flexible ? GridUnitType::Star : GridUnitType::Auto });
        Grid::SetColumn(child, static_cast<int>(grid.ColumnDefinitions().Size()));
        grid.ColumnDefinitions().Append(column);
        grid.Children().Append(child);
    }

    static void Row(Grid const& grid, FrameworkElement const& child, bool flexible = false)
    {
        RowDefinition row;
        row.Height(GridLength{ 1, flexible ? GridUnitType::Star : GridUnitType::Auto });
        Grid::SetRow(child, static_cast<int>(grid.RowDefinitions().Size()));
        grid.RowDefinitions().Append(row);
        grid.Children().Append(child);
    }

    Border Card(UIElement const& child)
    {
        Border border;
        border.Style(PanelStyle(L"Card"));
        border.Child(child);
        return border;
    }

    Button Action(hstring const& label, bool accent = false)
    {
        Button button;
        if (accent && accentButton) button.Style(accentButton);
        button.Content(Label(label));
        button.HorizontalAlignment(HorizontalAlignment::Stretch);
        button.VerticalAlignment(VerticalAlignment::Stretch);
        button.MinWidth(0);
        button.MinHeight(36);
        AutomationProperties::SetName(button, label);
        return button;
    }

    void Highlight()
    {
        for (int i = 0; i < 3; ++i)
        {
            indicators[i].Visibility(i == selected ? Visibility::Visible : Visibility::Collapsed);
            auto label = tabs[i].Content().as<TextBlock>();
            label.Style(i == selected ? nullptr : PanelStyle(L"SecondaryText"));
            label.FontWeight(Text::FontWeights::SemiBold());
            label.TextAlignment(TextAlignment::Center);
        }
    }

    void FitTabs()
    {
        double available = navigation.ActualWidth() - refresh.Width() - 3 * navigation.ColumnSpacing();
        if (available <= 0) return;
        TextBlock measure;
        measure.FontWeight(Text::FontWeights::SemiBold());
        measure.Language(page.Language());
        std::array<double, 3> widths;
        double total = 0;
        for (int size = 15; size >= 12; --size)
        {
            measure.FontSize(size);
            total = 0;
            for (int i = 0; i < 3; ++i)
            {
                measure.Text(AutomationProperties::GetName(tabs[i]));
                measure.Measure(Size{ 1000,100 });
                widths[i] = measure.DesiredSize().Width + 12;
                total += widths[i];
            }
            if (total <= available) break;
        }
        bool equal = *std::max_element(widths.begin(), widths.end()) * 3 <= available;
        for (int i = 0; i < 3; ++i)
        {
            tabs[i].Content().as<TextBlock>().FontSize(measure.FontSize());
            double width = equal ? 1 : widths[i] + std::max(0.0, available - total) / 3;
            navigation.ColumnDefinitions().GetAt(i).Width(GridLength{ width,GridUnitType::Star });
        }
    }

    void Initialise(ElementTheme theme, Collections::IPropertySet const& settings)
    {
        page.RequestedTheme(theme);
        LoadStyles();
        page.XYFocusKeyboardNavigation(XYFocusKeyboardNavigationMode::Enabled);
        cache = settings;
        auto const& language = InitialLanguage(unbox_value_or<hstring>(cache.TryLookup(L"Culture"), L""));
        SetLanguage(language.culture);
        openLabel = language.open;
        installLabel = language.install;
        wchar_t const* labels[]{ language.main, language.custom, language.adaptive };
        navigation.ColumnSpacing(4);
        SolidColorBrush transparent(Colors::Transparent());
        for (int i = 0; i < 3; ++i)
        {
            tabs[i] = Action(labels[i]);
            tabs[i].Padding(Thickness{ 4,6,4,8 });
            tabs[i].CornerRadius(CornerRadius{ 5,5,5,5 });
            tabs[i].Background(transparent);
            tabs[i].BorderBrush(transparent);
            tabs[i].Click(Handle([i](WidgetPanel& panel, auto const&, auto const&) { panel.Change(i); }));
            indicators[i].Style(PanelStyle(L"Indicator"));
            tabs[i].Content().as<TextBlock>().SizeChanged([line = indicators[i]](auto const&, SizeChangedEventArgs const& args)
            {
                line.Width(args.NewSize().Width);
            });
            Grid tab;
            tab.Children().Append(tabs[i]);
            tab.Children().Append(indicators[i]);
            Column(navigation, tab);
        }
        Highlight();
        refresh = Action(language.refresh);
        ToolTipService::SetToolTip(refresh, box_value(hstring(language.refresh)));
        refresh.Content(Icon(L"\uF190", 22));
        refresh.Padding(Thickness{ 0,0,0,0 });
        refresh.Width(36);
        refresh.Click(Handle([](WidgetPanel& panel, auto const&, auto const&) { panel.Refresh(); }));
        Column(navigation, refresh, false);
        navigation.SizeChanged(Handle([](WidgetPanel& panel, auto const&, SizeChangedEventArgs const& args)
        {
            if (args.PreviousSize().Width != args.NewSize().Width) panel.FitTabs();
        }));
        constexpr Thickness contentInset{ 16,0,16,0 };
        root.Padding(Thickness{ 0,8,0,8 });
        toolbar.Padding(contentInset);
        scrollContent.Padding(contentInset);
        footer.Padding(contentInset);
        controls.Visibility(Visibility::Collapsed);
        controls.SizeChanged(Handle([](WidgetPanel& panel, auto const&, SizeChangedEventArgs const&) { panel.FitChoiceLists(); }));
        root.Children().Append(controls);
        launch = Action(openLabel, true);
        launch.Margin(contentInset);
        launch.VerticalAlignment(VerticalAlignment::Center);
        launch.Visibility(Visibility::Collapsed);
        launch.Click(Handle([](WidgetPanel& panel, auto const&, auto const&) { panel.Launch(); }));
        root.Children().Append(launch);
        connectionProgress.Height(2);
        connectionProgress.Margin(contentInset);
        connectionProgress.VerticalAlignment(VerticalAlignment::Top);
        connectionProgress.Visibility(Visibility::Collapsed);
        root.Children().Append(connectionProgress);
        Row(toolbar, navigation);
        Grid track;
        track.Height(8);
        progress.Height(2);
        track.Children().Append(progress);
        Row(toolbar, track);
        status.TextWrapping(TextWrapping::Wrap);
        status.Margin(Thickness{ 4,0,4,8 });
        status.Visibility(Visibility::Collapsed);
        Row(toolbar, selector);
        Row(toolbar, status);
        Row(controls, toolbar);
        body.Spacing(8);
        footer.ColumnSpacing(8);
        scroll.Resources().Insert(box_value(L"ScrollBarSize"), box_value(12.0));
        scroll.VerticalScrollBarVisibility(ScrollBarVisibility::Auto);
        scroll.HorizontalScrollBarVisibility(ScrollBarVisibility::Disabled);
        scrollContent.Children().Append(body);
        scroll.Content(scrollContent);
        auto fitStatus = Handle([](WidgetPanel& panel, auto const&, SizeChangedEventArgs const&) { panel.FitStatus(); });
        scroll.SizeChanged(fitStatus);
        status.SizeChanged(fitStatus);
        Row(controls, scroll, true);
        Row(controls, footer);
        page.Content(root);
        page.Loaded(Handle([](WidgetPanel& panel, auto const&, auto const&)
        {
            if (panel.launch.Visibility() == Visibility::Visible) panel.launch.Focus(FocusState::Programmatic);
            else panel.tabs[panel.selected].Focus(FocusState::Programmatic);
        }));
        delay.Interval(200ms);
        delay.Tick(Handle([](WidgetPanel& panel, auto const&, auto const&) { panel.Flush(); }));
        timeout.Tick(Handle([](WidgetPanel& panel, auto const&, auto const&) { panel.Failed(); }));
        page.PreviewKeyDown(Handle([](WidgetPanel& panel, auto const&, KeyRoutedEventArgs const& args)
        {
            using Windows::System::VirtualKey;
            if (panel.controls.Visibility() != Visibility::Visible) return;
            auto key = args.OriginalKey();
            if (key == VirtualKey::GamepadLeftTrigger || key == VirtualKey::GamepadRightTrigger)
            {
                auto focused = FocusManager::GetFocusedElement(panel.page.XamlRoot()).try_as<DependencyObject>();
                while (focused)
                {
                    if (auto control = focused.try_as<Control>(); control && control.IsFocusEngaged()) return;
                    if (auto combo = focused.try_as<ComboBox>(); combo && combo.IsDropDownOpen()) return;
                    focused = VisualTreeHelper::GetParent(focused);
                }
                if (!args.KeyStatus().WasKeyDown)
                    panel.Change((panel.selected + (key == VirtualKey::GamepadRightTrigger ? 1 : 2)) % 3);
                args.Handled(true);
            }
        }));
    }

    void Clear()
    {
        body.Children().Clear();
        selector.Children().Clear();
        selector.Margin(Thickness{});
        footer.Children().Clear();
        footer.ColumnDefinitions().Clear();
        footer.Margin(Thickness{});
        sections.clear();
        activePremade.clear();
        dependencies.clear();
        inputs.clear();
        rows.clear();
    }

    void VisibilityFor(hstring const& id, bool enabled)
    {
        for (auto const& [child, parent] : dependencies)
        {
            if (parent != id) continue;
            rows.at(child).Visibility(enabled ? Visibility::Visible : Visibility::Collapsed);
            auto toggle = inputs.at(child).try_as<ToggleSwitch>();
            if (toggle) VisibilityFor(child, enabled && toggle.IsOn());
        }
    }

    CheckBox Check(JsonObject const& item, bool labelled)
    {
        auto id = item.GetNamedString(L"Id");
        auto label = item.GetNamedString(L"Label");
        CheckBox check;
        check.IsChecked(item.GetNamedString(L"Value") == L"true");
        check.IsEnabled(item.GetNamedBoolean(L"Enabled"));
        check.VerticalAlignment(VerticalAlignment::Center);
        check.MinWidth(0);
        if (labelled) check.Content(Label(label));
        else
        {
            check.Width(20);
            check.MinHeight(20);
            check.Padding(Thickness{});
        }
        AutomationProperties::SetName(check, label);
        check.Click(Handle([id](WidgetPanel& panel, IInspectable const& sender, auto const&)
        {
            auto checked = sender.as<CheckBox>().IsChecked();
            if (!panel.updating && checked) panel.Set(id, checked.Value() ? L"true" : L"false");
        }));
        inputs.emplace(id, check);
        return check;
    }

    Control Number(Slider const& slider, hstring const& label)
    {
        auto number = numberType.ActivateInstance().as<Control>();
        number.MinWidth(0);
        number.Width(96);
        number.IsEnabled(slider.IsEnabled());
        AutomationProperties::SetName(number, label);
        numberType.GetMember(L"Minimum").SetValue(number, box_value(slider.Minimum()));
        numberType.GetMember(L"Maximum").SetValue(number, box_value(slider.Maximum()));
        numberType.GetMember(L"SmallChange").SetValue(number, box_value(slider.SmallChange()));
        auto value = numberType.GetMember(L"Value");
        value.SetValue(number, box_value(slider.Value()));
        auto placement = numberType.GetMember(L"SpinButtonPlacementMode");
        placement.SetValue(number, placement.Type().CreateFromString(L"Compact"));
        Windows::UI::Xaml::Data::Binding binding;
        binding.Path(PropertyPath(L"Value"));
        binding.Source(number);
        binding.Mode(Windows::UI::Xaml::Data::BindingMode::TwoWay);
        slider.SetBinding(Primitives::RangeBase::ValueProperty(), binding);
        number.IsFocusEngagementEnabled(true);
        number.PreviewKeyDown(Handle([weak = make_weak(slider)](WidgetPanel&, IInspectable const& sender, KeyRoutedEventArgs const& args)
        {
            using Windows::System::VirtualKey;
            if (!sender.as<Control>().IsFocusEngaged()) return;
            auto field = weak.get();
            if (!field) return;
            auto key = args.OriginalKey();
            double offset;
            if (key == VirtualKey::GamepadDPadLeft || key == VirtualKey::GamepadLeftThumbstickLeft) offset = -field.SmallChange();
            else if (key == VirtualKey::GamepadDPadRight || key == VirtualKey::GamepadLeftThumbstickRight) offset = field.SmallChange();
            else return;
            field.Value(std::clamp(field.Value() + offset, field.Minimum(), field.Maximum()));
            args.Handled(true);
        }));
        return number;
    }

    static FrameworkElement FieldLabel(TextBlock const& label, hstring const& tip, Control const& input)
    {
        if (tip.empty()) return label;
        Grid caption;
        caption.HorizontalAlignment(HorizontalAlignment::Left);
        caption.ColumnSpacing(6);
        Column(caption, label);
        auto info = Icon(L"\uF4A3", 16);
        ToolTipService::SetToolTip(info, box_value(tip));
        AutomationProperties::SetHelpText(input, tip);
        Column(caption, info, false);
        return caption;
    }

    FrameworkElement SliderRow(JsonObject const& item, JsonObject const& option)
    {
        auto id = item.GetNamedString(L"Id");
        auto label = item.GetNamedString(L"Label");
        Slider slider;
        slider.Minimum(item.GetNamedNumber(L"Min"));
        slider.Maximum(item.GetNamedNumber(L"Max"));
        slider.StepFrequency(item.GetNamedNumber(L"Step"));
        slider.SmallChange(slider.StepFrequency());
        slider.Value(_wtoi(item.GetNamedString(L"Value").c_str()));
        slider.IsThumbToolTipEnabled(false);
        slider.IsFocusEngagementEnabled(true);
        slider.IsEnabled(item.GetNamedBoolean(L"Enabled"));
        slider.VerticalAlignment(VerticalAlignment::Center);
        AutomationProperties::SetName(slider, label);
        inputs.emplace(id, slider);

        Control number{ nullptr };
        StackPanel stack;
        if (selected == 0)
        {
            auto unit = item.GetNamedString(L"Unit", L"");
            auto reading = Label(item.GetNamedString(L"Value") + unit);
            reading.Style(PanelStyle(L"Reading"));
            Grid caption;
            caption.ColumnSpacing(8);
            if (id == L"volume" || std::wstring_view(id).starts_with(L"brightness:"))
                Column(caption, Icon(id == L"volume" ? L"\uEB42" : L"\uE1F7"), false);
            Column(caption, Label(label));
            Column(caption, reading, false);
            stack.Children().Append(caption);
            stack.Children().Append(slider);
            slider.ValueChanged([reading, unit](auto const&, Primitives::RangeBaseValueChangedEventArgs const& args)
            {
                reading.Text(to_hstring(static_cast<int>(args.NewValue())) + unit);
            });
        }
        else
        {
            stack.Spacing(8);
            auto tip = option ? option.GetNamedString(L"ToolTip", L"") : hstring{};
            stack.Children().Append(FieldLabel(Caption(label), tip, slider));
            Grid line;
            line.ColumnSpacing(12);
            if (option) Column(line, Check(option, false), false);
            if (id == L"MinPower" && inputs.contains(L"Power"))
                slider.Maximum(inputs.at(L"Power").as<Slider>().Value());
            number = Number(slider, label);
            if (!tip.empty()) AutomationProperties::SetHelpText(number, tip);
            if (id == L"MinPower" && inputs.contains(L"Power"))
            {
                inputs.at(L"Power").as<Slider>().ValueChanged(Handle([field = make_weak(slider), box = make_weak(number)]
                    (WidgetPanel& panel, auto const&, Primitives::RangeBaseValueChangedEventArgs const& args)
                {
                    auto limit = field.get();
                    auto input = box.get();
                    if (!limit || !input) return;
                    auto maximum = args.NewValue();
                    if (limit.Value() > maximum) limit.Value(maximum);
                    limit.Maximum(maximum);
                    panel.numberType.GetMember(L"Maximum").SetValue(input, box_value(maximum));
                }));
            }
            Column(line, number, false);
            Column(line, slider);
            stack.Children().Append(line);
        }
        slider.ValueChanged(Handle([id, number, last = slider.Value()](WidgetPanel& panel, IInspectable const& sender,
            Primitives::RangeBaseValueChangedEventArgs const& args) mutable
        {
            auto field = sender.as<Slider>();
            auto input = args.NewValue();
            auto step = field.SmallChange();
            auto value = std::isfinite(input) ? std::clamp(field.Minimum() + std::round((input - field.Minimum()) / step) * step,
                field.Minimum(), field.Maximum()) : last;
            if (value != input)
            {
                if (number) panel.numberType.GetMember(L"Value").SetValue(number, box_value(value));
                if (field.Value() != value) field.Value(value);
                return;
            }
            if (std::exchange(last, value) != value && !panel.updating) panel.Set(id, to_hstring(static_cast<int>(value)));
        }));
        return stack;
    }

    ToggleSwitch Switch(JsonObject const& item)
    {
        auto id = item.GetNamedString(L"Id");
        ToggleSwitch toggle;
        toggle.OffContent(nullptr);
        toggle.OnContent(nullptr);
        toggle.MinWidth(0);
        toggle.IsOn(item.GetNamedString(L"Value") == L"true");
        toggle.IsEnabled(item.GetNamedBoolean(L"Enabled"));
        toggle.Toggled(Handle([id](WidgetPanel& panel, IInspectable const& sender, auto const&)
        {
            if (!panel.updating) panel.Set(id, sender.as<ToggleSwitch>().IsOn() ? L"true" : L"false");
        }));
        auto label = item.GetNamedString(L"Label");
        AutomationProperties::SetName(toggle, id == L"PresetAutoSwitch" ? label + L" " + preset : label);
        inputs.emplace(id, toggle);
        return toggle;
    }

    FrameworkElement ToggleRow(JsonObject const& item)
    {
        auto id = item.GetNamedString(L"Id");
        if (id == L"Automatic" || item.GetNamedString(L"DependsOn", L"") == L"Sr") return Check(item, true);
        Grid line;
        line.ColumnSpacing(10);
        if (id == L"AsusEco" || id == L"AsusUltimate")
            Column(line, Icon(id == L"AsusEco" ? L"\uF4D1" : L"\uE605"), false);
        auto label = Label(item.GetNamedString(L"Label"));
        auto toggle = Switch(item);
        if (id == L"PresetAutoSwitch")
        {
            StackPanel profile;
            profile.VerticalAlignment(VerticalAlignment::Center);
            profile.Children().Append(label);
            auto detail = Label(preset, 12);
            detail.Style(PanelStyle(L"SecondaryText"));
            detail.MaxLines(2);
            detail.TextTrimming(TextTrimming::CharacterEllipsis);
            profile.Children().Append(detail);
            Column(line, profile);
        }
        else Column(line, label);
        auto tip = item.GetNamedString(L"ToolTip", L"");
        if (!tip.empty())
        {
            ToolTipService::SetToolTip(toggle, box_value(tip));
            AutomationProperties::SetHelpText(toggle, tip);
        }
        Column(line, toggle, false);
        return line;
    }

    FrameworkElement ChoiceRow(JsonObject const& item)
    {
        auto id = item.GetNamedString(L"Id");
        auto label = item.GetNamedString(L"Label");
        auto value = item.GetNamedString(L"Value", L"");
        auto options = item.GetNamedArray(L"Choices");
        auto immediate = item.GetNamedString(L"Kind") == L"Preset";
        if (immediate) preset = value;
        ComboBox combo;
        combo.HorizontalAlignment(HorizontalAlignment::Stretch);
        combo.SelectionChangedTrigger(ComboBoxSelectionChangedTrigger::Committed);
        combo.MinWidth(0);
        if (selected != 0)
        {
            combo.HorizontalContentAlignment(HorizontalAlignment::Stretch);
            combo.ItemTemplate(page.Resources().Lookup(box_value(hstring(immediate ? L"PresetText" : L"ChoiceText"))).as<DataTemplate>());
        }
        combo.IsEnabled(item.GetNamedBoolean(L"Enabled") && options.Size() > 0);
        AutomationProperties::SetName(combo, label);
        for (auto const& option : options)
        {
            auto choice = option.GetObject();
            combo.Items().Append(box_value(choice.GetNamedString(L"Label")));
            if (value == choice.GetNamedString(L"Id")) combo.SelectedIndex(combo.Items().Size() - 1);
        }
        combo.SelectionChanged(Handle([id, immediate, options](WidgetPanel& panel, auto const& sender, auto const&)
        {
            auto index = sender.template as<ComboBox>().SelectedIndex();
            if (panel.updating || index < 0 || static_cast<uint32_t>(index) >= options.Size()) return;
            auto choice = options.GetObjectAt(index).GetNamedString(L"Id");
            if (immediate)
            {
                panel.updating = true;
                auto combo = sender.template as<ComboBox>();
                int previous = -1;
                for (uint32_t i = 0; i < options.Size(); ++i)
                    if (options.GetObjectAt(i).GetNamedString(L"Id") == panel.preset) previous = static_cast<int>(i);
                combo.SelectedIndex(previous);
                panel.updating = false;
                panel.Send(L"Select", choice);
            }
            else panel.Set(id, choice);
        }));
        inputs.emplace(id, combo);
        if (immediate || selected == 0)
        {
            Grid line;
            line.ColumnSpacing(12);
            auto title = Label(label);
            title.FontWeight(Text::FontWeights::Medium());
            combo.MinHeight(36);
            if (immediate)
            {
                title.MaxWidth(144);
                if (combo.SelectedItem()) ToolTipService::SetToolTip(combo, combo.SelectedItem());
            }
            else
            {
                Column(line, Icon(L"\uF359"), false);
                combo.Width(112);
            }
            Column(line, title, !immediate);
            Column(line, combo, immediate);
            return line;
        }
        StackPanel stack;
        stack.Spacing(6);
        stack.Children().Append(Caption(label));
        stack.Children().Append(combo);
        return stack;
    }

    Primitives::ToggleButton Tile(hstring const& label, hstring const& glyph, bool active, bool profile = false)
    {
        Primitives::ToggleButton tile;
        tile.IsChecked(active);
        tile.HorizontalAlignment(HorizontalAlignment::Stretch);
        tile.VerticalAlignment(VerticalAlignment::Stretch);
        tile.MinWidth(0);
        tile.MinHeight(44);
        tile.Padding(profile ? Thickness{ 4,5,4,5 } : Thickness{ 3,8,3,8 });
        AutomationProperties::SetName(tile, label);
        Grid content;
        auto text = Label(label, profile ? 15 : 12);
        text.TextAlignment(TextAlignment::Center);
        if (profile)
        {
            content.ColumnSpacing(8);
            Column(content, Icon(glyph, 22), false);
            Column(content, text);
        }
        else
        {
            content.RowSpacing(6);
            Row(content, Icon(glyph));
            Row(content, text);
        }
        tile.Content(content);
        return tile;
    }

    static void FitTiles(Grid const& grid, bool profiles)
    {
        if (grid.Children().Size() != 4) return;
        double minimumWidth = profiles ? 136 : 64;
        TextBlock measure;
        measure.FontSize(profiles ? 15 : 12);
        measure.FontWeight(Text::FontWeights::SemiBold());
        for (auto const& tile : grid.Children())
        {
            measure.Text(AutomationProperties::GetName(tile));
            measure.Measure(Size{ 600,100 });
            minimumWidth = std::max(minimumWidth, measure.DesiredSize().Width + (profiles ? 40.0 : 8.0));
        }
        for (int i = 0; i < 2; ++i)
        {
            RowDefinition row;
            row.Height(GridLength{ 1,GridUnitType::Auto });
            grid.RowDefinitions().Append(row);
        }
        grid.SizeChanged([minimum = minimumWidth * 4 + grid.ColumnSpacing() * 3](IInspectable const& sender, SizeChangedEventArgs const& args)
        {
            auto tiles = sender.as<Grid>();
            int span = args.NewSize().Width < minimum ? 2 : 1;
            if (Grid::GetColumnSpan(tiles.Children().GetAt(0).as<FrameworkElement>()) == span) return;
            tiles.RowSpacing(span == 2 ? tiles.ColumnSpacing() : 0);
            for (int i = 0; i < 4; ++i)
            {
                auto tile = tiles.Children().GetAt(i).as<FrameworkElement>();
                Grid::SetRow(tile, i * span / 4);
                Grid::SetColumn(tile, i * span % 4);
                Grid::SetColumnSpan(tile, span);
            }
        });
    }

    void Premade(JsonObject const& item)
    {
        auto label = Label(item.GetNamedString(L"Label"), 15);
        label.FontWeight(Text::FontWeights::SemiBold());
        label.Margin(Thickness{ 0,4,0,0 });
        body.Children().Append(label);
        Grid tiles;
        tiles.ColumnSpacing(8);
        static constexpr wchar_t const* icons[]{ L"\uF4D1", L"\uEA50", L"\uF4C7", L"\uE605" };
        activePremade = item.GetNamedString(L"Value", L"");
        for (auto const& option : item.GetNamedArray(L"Choices"))
        {
            auto choice = option.GetObject();
            auto id = choice.GetNamedString(L"Id");
            bool active = id == activePremade;
            auto button = Tile(choice.GetNamedString(L"Label"), icons[tiles.Children().Size() % 4], active, true);
            button.Click(Handle([id](WidgetPanel& panel, IInspectable const& sender, auto const&)
            {
                sender.as<Primitives::ToggleButton>().IsChecked(panel.activePremade == id);
                panel.Send(L"Select", id);
            }));
            inputs.emplace(id, button);
            Column(tiles, button);
        }
        FitTiles(tiles, true);
        auto card = Card(tiles);
        card.Padding(Thickness{ 6,6,6,6 });
        body.Children().Append(card);
    }

    void Localise(JsonObject const& state)
    {
        auto labels = state.GetNamedArray(L"Tabs");
        for (int i = 0; i < 3; ++i)
        {
            auto text = labels.GetStringAt(i);
            tabs[i].Content().as<TextBlock>().Text(text);
            AutomationProperties::SetName(tabs[i], text);
        }
        auto update = state.GetNamedString(L"Refresh");
        AutomationProperties::SetName(refresh, update);
        ToolTipService::SetToolTip(refresh, box_value(update));
        auto culture = state.GetNamedString(L"Culture");
        if (page.Language() != culture)
        {
            auto const& language = InitialLanguage(culture);
            openLabel = language.open;
            installLabel = language.install;
            SetLanguage(culture);
            FitTabs();
        }
        if (unbox_value_or<hstring>(cache.TryLookup(L"Culture"), L"") != culture)
            cache.Insert(L"Culture", box_value(culture));
    }

    void Sync(JsonObject const& state, hstring const& id)
    {
        auto slider = inputs.at(id).try_as<Slider>();
        bool updated = false;
        for (auto const& entry : state.GetNamedArray(L"Controls"))
        {
            auto item = entry.GetObject();
            auto key = item.GetNamedString(L"Id");
            if (key == L"Premade") SelectPremade(item.GetNamedString(L"Value", L""));
            if (slider && key == id)
            {
                updating = true;
                slider.Value(_wtoi(item.GetNamedString(L"Value").c_str()));
                updating = false;
                updated = true;
            }
        }
        if (!updated) Render(state, L"Set", id);
    }

    static hstring GroupIcon(hstring const& id)
    {
        if (id == L"overlayScale") return L"\uE49E";
        if (id == L"WindowsBoostMode" || id == L"WindowsMinStateEnabled") return L"\uEA50";
        if (id == L"TemperatureEnabled" || id == L"SkinTemperatureEnabled") return L"\uF78F";
        if (id == L"Temperature") return L"\uF8FD";
        if (id == L"Sr") return L"\uF489";
        if (id == L"AllCoreEnabled" || id == L"GfxCurveEnabled" || std::wstring_view(id).starts_with(L"CCD")) return L"\uED9B";
        if (id == L"IntelVoltage" || id == L"Nvidia" || id == L"GfxClockEnabled" || id == L"Tbo" ||
            std::wstring_view(id).starts_with(L"Vf")) return L"\uE9DC";
        return L"\uF60E";
    }

    StackPanel Section(hstring const& key, hstring const& label, JsonObject const& first, bool switched, bool expanded)
    {
        auto expander = expanderType.ActivateInstance().as<ContentControl>();
        expander.HorizontalAlignment(HorizontalAlignment::Stretch);
        expander.HorizontalContentAlignment(HorizontalAlignment::Stretch);
        expander.Padding(Thickness{ 12,12,12,12 });
        Grid header;
        header.ColumnSpacing(10);
        auto id = first.GetNamedString(L"Id");
        Column(header, Icon(GroupIcon(id)), false);
        auto title = Label(label);
        title.FontWeight(Text::FontWeights::Medium());
        Column(header, title);
        if (switched) Column(header, Switch(first), false);
        expanderType.GetMember(L"Header").SetValue(expander, header);
        expanderType.GetMember(L"IsExpanded").SetValue(expander, box_value(expanded));
        AutomationProperties::SetName(expander, label);
        StackPanel content;
        content.Spacing(std::wstring_view(id).starts_with(L"CCD") ? 8 : 10);
        if (switched)
        {
            ContentControl fields;
            fields.HorizontalContentAlignment(HorizontalAlignment::Stretch);
            fields.IsEnabled(first.GetNamedString(L"Value") == L"true");
            fields.Content(content);
            expander.Content(fields);
        }
        else expander.Content(content);
        sections.emplace(key, expander);
        body.Children().Append(expander);
        return content;
    }

    void AddAction(hstring const& kind, hstring const& label, bool enabled)
    {
        bool save = kind == L"Save" || (selected == 2 && kind == L"Apply");
        auto button = Action(label, !save);
        button.MinHeight(40);
        button.IsEnabled(enabled);
        button.Click(Handle([kind](WidgetPanel& panel, auto const&, auto const&) { panel.Send(kind); }));
        inputs.emplace(kind, button);
        if (save)
        {
            button.Width(50);
            button.Content(Icon(L"\uF67F", 24));
            ToolTipService::SetToolTip(button, box_value(label));
            footer.Children().InsertAt(0, button);
            ColumnDefinition column;
            column.Width(GridLength{ 1,GridUnitType::Auto });
            footer.ColumnDefinitions().InsertAt(0, column);
            if (footer.Children().Size() > 1) Grid::SetColumn(footer.Children().GetAt(1).as<Control>(), 1);
        }
        else
        {
            Grid content;
            content.ColumnSpacing(8);
            Column(content, Icon(kind == L"Start" ? L"\uF605" : kind == L"Stop" ? L"\uF72A" : L"\uE4F1", 22), false);
            Column(content, Label(label));
            button.Content(content);
            Column(footer, button);
        }
        footer.Margin(Thickness{ 0,8,0,0 });
    }

    void Render(JsonObject const& state, hstring const& action, hstring const& source)
    {
        updating = true;
        auto focused = FocusManager::GetFocusedElement(page.XamlRoot());
        hstring restore;
        for (auto const& [key, field] : inputs) if (focused == field) restore = key;
        if (action == L"Select") restore = selected == 0 ? source : L"Preset";
        if (action == L"Start") restore = L"Stop";
        if (action == L"Stop") restore = L"Start";
        if (action == L"Apply" || action == L"Save") restore = action;
        std::map<hstring, bool> expanded;
        for (auto const& [key, expander] : sections)
            expanded[key] = unbox_value<bool>(expanderType.GetMember(L"IsExpanded").GetValue(expander));
        Clear();
        Localise(state);
        Grid toggles;
        toggles.ColumnSpacing(8);
        StackPanel levels{ nullptr };
        hstring group;
        StackPanel content{ nullptr };
        preset.clear();
        auto items = state.GetNamedArray(L"Controls");
        for (uint32_t i = 0; i < items.Size(); ++i)
        {
            auto item = items.GetObjectAt(i);
            auto id = item.GetNamedString(L"Id");
            auto label = item.GetNamedString(L"Label");
            auto kind = item.GetNamedString(L"Kind");
            auto parent = item.GetNamedString(L"DependsOn", L"");
            if (selected == 0 && kind == L"Slider" && item.GetNamedString(L"Group", L"").empty())
            {
                if (!levels)
                {
                    levels = StackPanel();
                    levels.Spacing(8);
                    auto card = Card(levels);
                    card.Padding(Thickness{ 12,12,12,8 });
                    body.Children().Append(card);
                }
                levels.Children().Append(SliderRow(item, nullptr));
                continue;
            }
            if (kind == L"Apply" || kind == L"Start" || kind == L"Stop")
            {
                AddAction(kind, label, item.GetNamedBoolean(L"Enabled"));
                if (selected == 1 && kind == L"Apply")
                {
                    auto save = state.GetNamedString(L"Save", L"");
                    if (!save.empty()) AddAction(L"Save", save, !preset.empty());
                }
                continue;
            }
            if (selected == 0 && kind == L"Toggle")
            {
                if (toggles.Children().Size() == 0) body.Children().Append(toggles);
                bool on = item.GetNamedString(L"Value") == L"true";
                auto glyph = id == L"wifi" ? L"\uF8AC" : id == L"bluetooth" ? L"\uF1DE" :
                    id == L"overlay" ? L"\uE49E" : L"\uEB4A";
                auto button = Tile(label, glyph, on);
                button.IsEnabled(item.GetNamedBoolean(L"Enabled"));
                button.Click(Handle([id](WidgetPanel& panel, IInspectable const& sender, auto const&)
                {
                    panel.Set(id, sender.as<Primitives::ToggleButton>().IsChecked().Value() ? L"true" : L"false");
                }));
                inputs.emplace(id, button);
                Column(toggles, button);
                continue;
            }
            if (id == L"Premade")
            {
                Premade(item);
                continue;
            }
            if (kind == L"Preset")
            {
                selector.Children().Append(ChoiceRow(item));
                selector.Margin(Thickness{ 0,0,0,8 });
                continue;
            }
            bool switched = id == L"Nvidia" || id == L"Sr" || id == L"IntelVoltage" || id == L"Tbo";
            auto next = item.GetNamedString(L"Group", L"");
            if (switched) next = id;
            else if (!parent.empty() && sections.contains(parent)) next = parent;
            if (group != next)
            {
                group = next;
                content = nullptr;
                if (!group.empty())
                {
                    bool open = expanded.contains(group) ? expanded.at(group) :
                        selected != 0 && sections.empty() && !switched && !std::wstring_view(id).starts_with(L"CCD");
                    content = Section(group, switched ? label : group, item, switched, open);
                }
            }
            if (switched) continue;
            FrameworkElement row{ nullptr };
            if (kind == L"Toggle" && i + 1 < items.Size())
            {
                auto field = items.GetObjectAt(i + 1);
                if (field.GetNamedString(L"Kind") == L"Slider" && field.GetNamedString(L"DependsOn", L"") == id &&
                    field.GetNamedString(L"Label") == label)
                {
                    row = SliderRow(field, item);
                    ++i;
                }
            }
            if (!row)
                row = kind == L"Slider" ? SliderRow(item, nullptr) : kind == L"Toggle" ? ToggleRow(item) : ChoiceRow(item);
            if (id == L"CoreOffset" || id == L"CacheOffset") rows.emplace(id, row);
            else if (!parent.empty() && parent != group)
            {
                rows.emplace(id, row);
                dependencies.emplace(id, parent);
            }
            if (content) content.Children().Append(row);
            else body.Children().Append(Card(row));
        }
        FitTiles(toggles, false);
        FitChoiceLists();
        SyncIntelOffsets();
        for (auto const& [id, field] : inputs)
        {
            if (auto toggle = field.try_as<ToggleSwitch>(); toggle && !dependencies.contains(id))
                VisibilityFor(id, toggle.IsOn());
            else if (auto check = field.try_as<CheckBox>(); check && !dependencies.contains(id))
                VisibilityFor(id, check.IsChecked().Value());
        }
        updating = false;
        if (!restore.empty() && inputs.contains(restore) && inputs.at(restore).Focus(FocusState::Keyboard)) return;
        if (!focused || !restore.empty()) tabs[selected].Focus(FocusState::Keyboard);
    }
};

template<typename F> void PanelTarget::Post(F action) const
{
    if (!dispatcher || panel.expired()) return;
    try
    {
        dispatcher.TryRunAsync(CoreDispatcherPriority::Normal, [weak = panel, action = std::move(action)]
        {
            if (auto view = weak.lock(); view && !view->closed)
            {
                try { std::invoke(action, *view); }
                catch (hresult_error const&) { view->Failed(); }
            }
        });
    }
    catch (hresult_error const&) {}
}
