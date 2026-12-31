using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class GameBarService : IDisposable
{
    private const string Unavailable = "This setting is unavailable.";
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;

    internal GameBarService(Dispatcher dispatcher)
    {
        GameBarPackage.UpdateLocation();
        LastAppliedSettingsService.PremadeChanged += NotifySelection;
        listener = ListenAsync(dispatcher, stop.Token);
    }

    private static void NotifySelection()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\UXTU.Gamebar.Selection.v1", out var signal))
            {
                using (signal) signal.Set();
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Serilog.Log.Debug(error, "Could not notify Game Bar of the active preset");
        }
    }

    public void Dispose()
    {
        LastAppliedSettingsService.PremadeChanged -= NotifySelection;
        stop.Cancel();
    }

    internal Task StopAsync()
    {
        Dispose();
        return listener;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder family);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFullName(SafeProcessHandle process, ref int length, StringBuilder name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref int length, StringBuilder path);

    private static bool IsBridge(NamedPipeServerStream pipe, SecurityIdentifier user, int session)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) return false;
        using var client = Process.GetProcessById(pid);
        if (client.SessionId != session) return false;
        var size = 128;
        var family = new StringBuilder(size);
        if (GetPackageFamilyName(client.SafeHandle, ref size, family) != 0 || family.ToString() != GameBarPackage.Family) return false;
        size = 256;
        var name = new StringBuilder(size);
        if (GetPackageFullName(client.SafeHandle, ref size, name) != 0) return false;
        size = 1024;
        var path = new StringBuilder(size);
        if (GetPackagePathByFullName(name.ToString(), ref size, path) != 0 ||
            !string.Equals(client.MainModule?.FileName, Path.Combine(path.ToString(), "UXTU.Gamebar.Bridge.exe"),
                StringComparison.OrdinalIgnoreCase)) return false;

        var sameUser = false;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(true);
            sameUser = identity?.User == user;
        });
        return sameUser;
    }

    private static async Task ListenAsync(Dispatcher dispatcher, CancellationToken token)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user) return;
            using var process = Process.GetCurrentProcess();
            var session = process.SessionId;
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            using var pipe = NamedPipeServerStreamAcl.Create($"UXTU.Gamebar.v1.{session}", PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            NotifySelection();

            while (!token.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var header = new byte[4];
                    await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                    int size = BitConverter.ToInt32(header);
                    if (size is < 2 or > 32768 || !IsBridge(pipe, user, session)) continue;
                    var payload = new byte[size];
                    await pipe.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                    var request = JsonSerializer.Deserialize<GameBarRequest>(payload, Options);
                    if (request == null || !Valid(request)) continue;

                    timeout.CancelAfter(Timeout.Infinite);
                    var pending = await dispatcher.InvokeAsync(() => ProcessRequestAsync(request),
                        DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
                    var response = await pending.ConfigureAwait(false);
                    if (response.Length > 524288) continue;
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await pipe.WriteAsync(BitConverter.GetBytes(response.Length), timeout.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(response, timeout.Token).ConfigureAwait(false);
                    await pipe.ReadAsync(header.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not EndOfStreamException && !token.IsCancellationRequested)
                {
                    Serilog.Log.Debug(error, "Game Bar connection ended");
                }
                catch (EndOfStreamException) { }
                finally
                {
                    pipe.Disconnect();
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Serilog.Log.Error(error, "Game Bar controls are unavailable");
        }
        finally { NotifySelection(); }
    }

    private static bool Valid(GameBarRequest request)
    {
        if (request.Id?.Length > 512 || request.Value?.Length > 512 || request.Changes is { Count: > 128 } ||
            request.Changes?.Any(pair => pair.Key.Length is 0 or > 80 || pair.Value is null or { Length: > 512 }) == true) return false;
        if (request.Tab is not ("Main" or "Custom" or "Adaptive")) return false;
        return request.Action switch
        {
            "Read" => request.Id == null && request.Value == null && request.Changes == null,
            "Selection" => request.Tab == "Main" && request.Id == null && request.Value == null && request.Changes == null,
            "Set" => request.Tab == "Main" && request.Id != null && request.Value != null && request.Changes == null,
            "Select" => request.Id != null && (request.Id.Length > 0 || request.Tab == "Custom") &&
                request.Value == null && request.Changes == null,
            "Save" => request.Tab == "Custom" && !string.IsNullOrWhiteSpace(request.Id) && request.Value == null,
            "Apply" => request.Tab != "Main" && request.Value == null,
            "Start" => request.Tab == "Adaptive" && request.Value == null,
            "Stop" => request.Tab == "Adaptive" && request.Changes == null && request.Value == null,
            _ => false
        };
    }

    private static GameBarControl Localise(GameBarControl control, string tab)
    {
        var choices = control.Choices;
        if (choices != null && (control.Kind != "Preset" || tab == "Main"))
            choices = choices.Select(choice => choice with { Label = Get(choice.Label) }).ToList();
        else if (choices != null && tab == "Adaptive")
            choices = choices.Select(choice => choice.Id == "Default" ? choice with { Label = Get("Default") } : choice).ToList();
        else if (choices != null && tab == "Custom")
            choices = choices.Select(choice => choice.Id.Length == 0 ? choice with { Label = Get(choice.Label) } : choice).ToList();
        return control with
        {
            Label = Get(control.Label),
            Group = control.Group == null ? null : Get(control.Group),
            ToolTip = control.ToolTip == null ? null : Get(control.ToolTip),
            Choices = choices
        };
    }

    private static async Task<byte[]> ProcessRequestAsync(GameBarRequest request)
    {
        GameBarPanel panel;
        try
        {
            if (request.Tab == "Main")
            {
                if (request.Action == "Selection")
                    return JsonSerializer.SerializeToUtf8Bytes(new { Premade = GameBarTuning.ActivePremadeId() ?? "" });
                var read = new GameBarRequest("Main", "Read");
                var applied = request.Action == "Select" ? await GameBarTuning.HandleAsync(request) : null;
                GameBarPanel system;
                try
                {
                    system = await GameBarSystem.HandleAsync(request.Action == "Set" ? request : read);
                }
                catch (Exception error)
                {
                    Serilog.Log.Debug(error, "Game Bar system controls are unavailable");
                    system = new(new(), Unavailable, true);
                }
                var presets = await GameBarTuning.HandleAsync(read);
                var appearance = system.Controls.FindIndex(control => control.Id == "overlayScale");
                system.Controls.InsertRange(appearance < 0 ? system.Controls.Count : appearance, presets.Controls);
                panel = system with { Message = system.Message ?? applied?.Message, Error = system.Error || presets.Error || applied?.Error == true };
            }
            else panel = await GameBarTuning.HandleAsync(request);
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Unable to update the Game Bar widget");
            panel = new(new(), Unavailable, true);
        }

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            Tabs = new[] { Get("Main"), Get("Custom"), Get("Adaptive") },
            Refresh = Get("Refresh"),
            Save = request.Tab == "Custom" ? Get("Save current settings") : null,
            Offline = Get("Open UXTU"),
            Culture = CurrentCultureName,
            Message = panel.Message == null ? null : Get(panel.Message),
            panel.Error,
            Controls = panel.Controls.Select(control => Localise(control, request.Tab))
        }, Options);
    }
}
