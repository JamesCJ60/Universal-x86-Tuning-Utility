#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <msi.h>
#include <shellapi.h>
#include <shlobj.h>
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.ApplicationModel.AppService.h>
#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <atomic>
#include <chrono>
#include <memory>
#include <string>
#include <vector>

using namespace winrt;
using namespace Windows::ApplicationModel;
using namespace Windows::ApplicationModel::AppService;
using namespace Windows::Foundation;

namespace
{
    constexpr DWORD requestLimit = 32 * 1024;
    constexpr DWORD responseLimit = 512 * 1024;

    std::wstring DesktopApp(std::wstring directory)
    {
        if (directory.size() < 3 || directory[1] != L':' || directory[2] != L'\\' ||
            directory.find_first_of(L"\"/") != std::wstring::npos) return {};
        auto drive = GetDriveTypeW(directory.substr(0, 3).c_str());
        if (drive != DRIVE_FIXED && drive != DRIVE_REMOVABLE) return {};
        if (directory.back() != L'\\') directory += L'\\';
        auto path = directory + L"Universal x86 Tuning Utility.exe";
        DWORD ignored{};
        auto length = GetFileVersionInfoSizeW(path.c_str(), &ignored);
        if (!length) return {};
        std::vector<BYTE> data(length);
        if (!GetFileVersionInfoW(path.c_str(), 0, length, data.data())) return {};
        void* entry{};
        UINT size{};
        if (!VerQueryValueW(data.data(), LR"(\VarFileInfo\Translation)", &entry, &size) || size < 4) return {};
        auto language = static_cast<WORD const*>(entry);
        wchar_t key[64]{};
        swprintf_s(key, LR"(\StringFileInfo\%04x%04x\ProductName)", language[0], language[1]);
        if (!VerQueryValueW(data.data(), key, &entry, &size) || !size ||
            _wcsicmp(static_cast<wchar_t const*>(entry), L"Universal x86 Tuning Utility") != 0) return {};
        return path;
    }

    std::wstring FindDesktopApp()
    {
        wchar_t saved[32768]{};
        DWORD bytes = sizeof(saved);
        if (RegGetValueW(HKEY_CURRENT_USER, LR"(Software\JamesCJ60\UXTU)", L"GameBarDirectory",
            RRF_RT_REG_SZ, nullptr, saved, &bytes) == ERROR_SUCCESS)
        {
            auto app = DesktopApp(saved);
            if (!app.empty()) return app;
        }
        wchar_t programs[MAX_PATH]{};
        for (int folder : { CSIDL_PROGRAMS, CSIDL_COMMON_PROGRAMS })
        {
            if (FAILED(SHGetFolderPathW(nullptr, folder, nullptr, SHGFP_TYPE_CURRENT, programs))) continue;
            auto shortcut = std::wstring(programs) + LR"(\Universal x86 Tuning Utility.lnk)";
            wchar_t product[39]{}, component[39]{};
            if (MsiGetShortcutTargetW(shortcut.c_str(), product, nullptr, component) != ERROR_SUCCESS) continue;
            DWORD count = ARRAYSIZE(saved);
            if (MsiGetComponentPathW(product, component, saved, &count) != INSTALLSTATE_LOCAL) continue;
            std::wstring target(saved);
            auto app = DesktopApp(target.substr(0, target.find_last_of(L'\\')));
            if (!app.empty() && _wcsicmp(app.c_str(), target.c_str()) == 0) return app;
        }
        if (FAILED(SHGetFolderPathW(nullptr, CSIDL_PROGRAM_FILES, nullptr, SHGFP_TYPE_CURRENT, programs))) return {};
        return DesktopApp(std::wstring(programs) + LR"(\JamesCJ60\Universal x86 Tuning Utility)");
    }

    bool OpenDesktopApp(std::wstring const& app)
    {
        auto directory = app.substr(0, app.find_last_of(L'\\') + 1);
        SHELLEXECUTEINFOW launch{ sizeof(launch) };
        launch.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
        launch.lpVerb = L"open";
        launch.lpFile = app.c_str();
        launch.lpDirectory = directory.c_str();
        launch.nShow = SW_SHOWNORMAL;
        return ShellExecuteExW(&launch) != FALSE;
    }

    struct Bridge
    {
        handle stopped{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
        handle drained{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
        std::atomic_uint pending{};
        std::wstring path;

        Bridge()
        {
            DWORD session{};
            check_bool(stopped && drained && ProcessIdToSessionId(GetCurrentProcessId(), &session));
            path = LR"(\\.\pipe\UXTU.Gamebar.v1.)" + std::to_wstring(session);
        }

        file_handle Connect() const
        {
            auto open = [&]
            {
                return file_handle{ CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                    OPEN_EXISTING, FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr) };
            };
            auto pipe = open();
            if (!pipe && GetLastError() == ERROR_PIPE_BUSY && WaitNamedPipeW(path.c_str(), 1500))
                pipe = open();
            return pipe;
        }

        hstring Forward(hstring request) const
        {
            if (request.empty() || request.size() > requestLimit) return {};
            Windows::Data::Json::JsonObject message{ nullptr };
            if (!Windows::Data::Json::JsonObject::TryParse(request, message)) return {};
            bool open = message.GetNamedString(L"Action", L"") == L"Open";
            auto pipe = Connect();
            if (!pipe)
            {
                auto error = GetLastError();
                if (error == ERROR_PIPE_BUSY || error == ERROR_SEM_TIMEOUT) return LR"({"Installed":true})";
                auto app = FindDesktopApp();
                if (app.empty()) return LR"({"Installed":false})";
                if (open && OpenDesktopApp(app))
                {
                    auto until = GetTickCount64() + 15000;
                    while (GetTickCount64() < until && WaitForSingleObject(stopped.get(), 250) == WAIT_TIMEOUT)
                    {
                        pipe = Connect();
                        if (pipe) break;
                    }
                }
                if (!pipe) return LR"({"Installed":true})";
            }
            if (open) request = LR"({"Tab":"Main","Action":"Read"})";
            int length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, request.c_str(), request.size(),
                nullptr, 0, nullptr, nullptr);
            if (length <= 0 || length > static_cast<int>(requestLimit)) return {};

            std::string bytes(length, '\0');
            if (WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, request.c_str(), request.size(),
                bytes.data(), length, nullptr, nullptr) != length) return {};

            auto deadline = GetTickCount64() + 45000;
            handle ready{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            if (!ready) return {};
            HANDLE events[]{ stopped.get(), ready.get() };

            auto transfer = [&](bool write, void* data, DWORD count)
            {
                auto cursor = static_cast<char*>(data);
                while (count != 0)
                {
                    auto now = GetTickCount64();
                    if (now >= deadline || WaitForSingleObject(stopped.get(), 0) != WAIT_TIMEOUT) return false;
                    OVERLAPPED io{};
                    io.hEvent = ready.get();
                    DWORD done{};
                    BOOL complete = write ? WriteFile(pipe.get(), cursor, count, nullptr, &io)
                                          : ReadFile(pipe.get(), cursor, count, nullptr, &io);
                    if (!complete)
                    {
                        if (GetLastError() != ERROR_IO_PENDING) return false;
                        if (WaitForMultipleObjects(2, events, FALSE, static_cast<DWORD>(deadline - now)) != WAIT_OBJECT_0 + 1)
                        {
                            CancelIoEx(pipe.get(), &io);
                            GetOverlappedResult(pipe.get(), &io, &done, TRUE);
                            return false;
                        }
                    }
                    if (!GetOverlappedResult(pipe.get(), &io, &done, FALSE) || !done || done > count) return false;
                    cursor += done;
                    count -= done;
                }
                return true;
            };

            DWORD size = static_cast<DWORD>(length);
            if (!transfer(true, &size, sizeof(size)) || !transfer(true, bytes.data(), size) ||
                !transfer(false, &size, sizeof(size)) || !size || size > responseLimit) return {};
            bytes.resize(size);
            if (!transfer(false, bytes.data(), size)) return {};
            pipe.close();

            std::wstring response(size, L'\0');
            int chars = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, bytes.data(), size, response.data(), size);
            return hstring{ response.data(), static_cast<uint32_t>(chars) };
        }
    };

    fire_and_forget Relay(std::shared_ptr<Bridge> bridge, AppServiceRequestReceivedEventArgs args)
    {
        ++bridge->pending;
        AppServiceDeferral deferral{ nullptr };
        try
        {
            deferral = args.GetDeferral();
            co_await resume_background();
            auto request = args.Request();
            hstring reply;
            try
            {
                auto value = request.Message().TryLookup(L"Request");
                reply = bridge->Forward(unbox_value_or<hstring>(value, {}));
            }
            catch (...) { reply.clear(); }
            Collections::ValueSet response;
            response.Insert(L"Response", box_value(reply));
            if (co_await request.SendResponseAsync(response) != AppServiceResponseStatus::Success)
                SetEvent(bridge->stopped.get());
        }
        catch (...) { SetEvent(bridge->stopped.get()); }

        try { if (deferral) deferral.Complete(); }
        catch (...) { SetEvent(bridge->stopped.get()); }
        if (--bridge->pending == 0 && WaitForSingleObject(bridge->stopped.get(), 0) == WAIT_OBJECT_0)
            SetEvent(bridge->drained.get());
    }

    int Run()
    {
        auto bridge = std::make_shared<Bridge>();
        AppServiceConnection connection;
        connection.PackageFamilyName(Package::Current().Id().FamilyName());
        connection.AppServiceName(L"UXTU.Gamebar");
        connection.RequestReceived([bridge](auto const&, auto const& args) { Relay(bridge, args); });
        connection.ServiceClosed([bridge](auto const&, auto const&) { SetEvent(bridge->stopped.get()); });
        handle selection{ CreateEventW(nullptr, FALSE, FALSE, LR"(Local\UXTU.Gamebar.Selection.v1)") };
        auto opening = connection.OpenAsync();
        if (opening.wait_for(std::chrono::seconds(10)) != AsyncStatus::Completed ||
            opening.GetResults() != AppServiceConnectionStatus::Success)
        {
            opening.Cancel();
            connection.Close();
            return 1;
        }
        HANDLE events[]{ bridge->stopped.get(), selection.get() };
        DWORD result;
        while ((result = WaitForMultipleObjects(selection ? 2 : 1, events, FALSE, INFINITE)) == WAIT_OBJECT_0 + 1)
        {
            try
            {
                ResetEvent(selection.get());
                Collections::ValueSet message;
                message.Insert(L"SelectionChanged", box_value(true));
                auto notify = connection.SendMessageAsync(message);
                if (notify.wait_for(std::chrono::seconds(2)) == AsyncStatus::Started) notify.Cancel();
            }
            catch (hresult_error const&) { selection.close(); }
        }
        connection.Close();
        if (bridge->pending != 0) WaitForSingleObject(bridge->drained.get(), 2000);
        return result == WAIT_OBJECT_0 ? 0 : 1;
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    try
    {
        init_apartment(apartment_type::multi_threaded);
        auto result = Run();
        uninit_apartment();
        return result;
    }
    catch (...) { return 1; }
}
