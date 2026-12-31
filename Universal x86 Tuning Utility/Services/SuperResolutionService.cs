using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using Universal_x86_Tuning_Utility.SuperResolution.Models;
using Universal_x86_Tuning_Utility.SuperResolution.Services;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class SuperResolutionService : IAsyncDisposable
{
    private const int Shortcut = 0x5352;
    private const int HotkeyMessage = 0x0312;
    private const int ActivateAppMessage = 0x001C;
    private const uint AltWithoutRepeat = 0x4001;
    private readonly HwndSource _source;
    private readonly OverlayManagerService _overlay;
    private readonly DispatcherTimer _focus = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly WindowCatalog _catalogue = new();
    private SuperResolutionProfile? _profile;
    private UpscaleSession? _session;
    private WindowTarget? _target;
    private Task _stopping = Task.CompletedTask;
    private bool _registered;
    private bool _disposed;
    private static volatile string? gameProfile;
    private static event Action? GameProfileChanged;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int process);

    public SuperResolutionService(HwndSource source, OverlayManagerService overlay)
    {
        _source = source;
        _overlay = overlay;
        _source.AddHook(OnMessage);
        _focus.Tick += CheckFocus;
        Settings.Default.PropertyChanged += SettingsChanged;
        GameProfileChanged += RequestRefresh;
        Refresh();
    }

    internal static void SetGameProfile(string? value)
    {
        if (gameProfile == value) return;
        gameProfile = value;
        GameProfileChanged?.Invoke();
    }

    public static void Apply(string value)
    {
        if (Settings.Default.SuperResolution == value)
            return;
        SuperResolutionOptions.Parse(value);
        Settings.Default.SuperResolution = value;
        Settings.Default.Save();
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Settings.SuperResolution))
            RequestRefresh();
    }

    private void RequestRefresh() => _source.Dispatcher.InvokeAsync(Refresh);

    private void Refresh()
    {
        if (_disposed) return;
        var value = gameProfile ?? Settings.Default.SuperResolution;
        try
        {
            var profile = string.IsNullOrEmpty(value) ? null : SuperResolutionOptions.Parse(value);
            if (profile == _profile) return;
            _profile = profile;
            var resume = profile?.Enabled == true && _target != null &&
                (_session?.IsRunning == true || profile.Recapture);
            _ = StopAsync(resume);
            if (resume) _focus.Start();
            if (profile?.Enabled != true)
                ReleaseShortcut();
            else if (!_registered)
            {
                _registered = RegisterHotKey(_source.Handle, Shortcut, AltWithoutRepeat, (uint)System.Windows.Forms.Keys.F);
                if (!_registered)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        catch (FormatException error)
        {
            _profile = null;
            ReleaseShortcut();
            _ = StopAsync();
            Report(error);
        }
        catch (Exception error)
        {
            Report(error);
        }
    }

    private void ReleaseShortcut()
    {
        if (_registered) UnregisterHotKey(_source.Handle, Shortcut);
        _registered = false;
    }

    private nint OnMessage(nint window, int message, nint id, nint data, ref bool handled)
    {
        if (message == ActivateAppMessage && id != 0 && !_registered && !_disposed && _profile?.Enabled == true)
            _registered = RegisterHotKey(window, Shortcut, AltWithoutRepeat, (uint)System.Windows.Forms.Keys.F);
        if (message == HotkeyMessage && id == Shortcut && _registered)
        {
            handled = true;
            if (_target != null)
                _ = StopAsync();
            else
                _ = StartAsync(WindowCatalog.GetForegroundRoot(out _));
        }
        return 0;
    }

    private async Task StartAsync(nint window)
    {
        if (_disposed || _profile?.Enabled != true || !_stopping.IsCompleted || _session != null) return;
        UpscaleSession? session = null;
        try
        {
            _target = _catalogue.FindCapturableWindow(window);
            if (_target == null)
                throw new InvalidOperationException("No capturable foreground window.");
            session = new UpscaleSession(_target, _profile.CreateConfiguration());
            _session = session;
            session.StatisticsUpdated += StatisticsUpdated;
            session.Faulted += Faulted;
            await session.StartAsync();
            if (_session != session) return;
            var current = _catalogue.FindCurrentHandle(_target);
            if (current != 0)
                _target = _target with { Handle = current };
            _overlay.RaiseForSuperResolution(_target.ProcessId);
            _focus.Start();
        }
        catch (Exception error)
        {
            if (_session != session) return;
            await StopAsync();
            Report(error);
        }
    }

    private void CheckFocus(object? sender, EventArgs args)
    {
        if (_target == null || !_stopping.IsCompleted) return;
        var foreground = WindowCatalog.GetForegroundRoot(out _);
        GetWindowThreadProcessId(foreground, out int process);
        if (_session != null)
        {
            if (process != _target.ProcessId)
                _ = StopAsync(_profile?.Recapture == true);
        }
        else if (process == _target.ProcessId && foreground == _target.Handle)
            _ = StartAsync(foreground);
        else
        {
            GetWindowThreadProcessId(_target.Handle, out int owner);
            if (owner != _target.ProcessId) _ = StopAsync();
        }
    }

    private void Faulted(object? sender, string message) =>
        _source.Dispatcher.InvokeAsync(() =>
        {
            if (sender != _session) return;
            _ = StopAsync();
            Serilog.Log.Warning("Super Resolution stopped. {Reason}", message);
        });

    private void StatisticsUpdated(object? sender, SessionStatistics sample) =>
        _source.Dispatcher.InvokeAsync(() =>
        {
            if (sender == _session) _overlay.UpdateSuperResolution(sample);
        });

    private Task StopAsync(bool resume = false)
    {
        if (!resume)
        {
            _target = null;
            _focus.Stop();
        }
        if (_session == null) return _stopping;
        var session = _session;
        _session = null;
        session.StatisticsUpdated -= StatisticsUpdated;
        session.Faulted -= Faulted;
        _overlay.UpdateSuperResolution(null);
        return _stopping = ReleaseAsync(session);
    }

    private async Task ReleaseAsync(UpscaleSession session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception error) { Report(error); }
    }

    private void Report(Exception error)
    {
        DiagnosticLogger.LogError(error, "Super Resolution failed");
        if (!_disposed)
            ToastNotification.ShowToastNotification("UXTU Super Resolution",
                error is UnauthorizedAccessException ? "Windows denied access to window capture." : "SR could not start. Check the log.");
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        Settings.Default.PropertyChanged -= SettingsChanged;
        GameProfileChanged -= RequestRefresh;
        _source.RemoveHook(OnMessage);
        ReleaseShortcut();
        return new ValueTask(StopAsync());
    }
}
