using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class AutomationPipe : IDisposable
{
    private static readonly string PipeName = Program.InstanceName + ".Automation.v1." +
        Process.GetCurrentProcess().SessionId;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _listener;

    internal AutomationPipe(Dispatcher dispatcher) => _listener = ListenAsync(dispatcher, _stop.Token);

    internal async Task StopAsync()
    {
        Dispose();
        await _listener;
    }

    public void Dispose() => _stop.Cancel();

    private static async Task ListenAsync(Dispatcher dispatcher, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var pipe = CreateServer(PipeName);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);

                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    var request = await ReadLineAsync(reader, 65_536, timeout.Token).ConfigureAwait(false);
                    if (request == null) continue;

                    bool elevated = false;
                    pipe.RunAsClient(() => elevated = IsAdministrator());
                    if (!elevated)
                    {
                        await writer.WriteLineAsync(JsonSerializer.Serialize(
                            AutomationResult.Fail(3, "Run tuning commands from an elevated terminal.")).AsMemory(), timeout.Token).ConfigureAwait(false);
                        continue;
                    }

                    var args = JsonSerializer.Deserialize<string[]>(request);
                    if (args == null) continue;
                    timeout.CancelAfter(Timeout.Infinite);
                    var pending = await dispatcher.InvokeAsync(() => AutomationCommands.ExecuteAsync(args),
                        DispatcherPriority.Normal, stop).Task.ConfigureAwait(false);
                    var response = await pending.ConfigureAwait(false);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (!stop.IsCancellationRequested)
                        DiagnosticLogger.LogDebug($"Automation connection ended: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogError(ex, "Failed to listen for tuning commands");
        }
    }

    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("The current Windows account has no security identifier.");
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    internal static async Task<AutomationResult?> TrySendAsync(string[] args)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Impersonation);
        try { await pipe.ConnectAsync(300).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(args).AsMemory(), timeout.Token).ConfigureAwait(false);
        await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
        var response = await ReadLineAsync(reader, 262_144, timeout.Token).ConfigureAwait(false);
        return response == null ? AutomationResult.Fail(5, "The connection closed before UXTU confirmed the result. Check its last-used settings before retrying.") :
            JsonSerializer.Deserialize<AutomationResult>(response) ?? AutomationResult.Fail(5, "UXTU returned an invalid response.");
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static async Task<string?> ReadLineAsync(TextReader reader, int limit, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var character = new char[1];
        while (await reader.ReadAsync(character.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
        {
            if (character[0] == '\n') return line.ToString();
            if (line.Length == limit) throw new IOException("The message exceeds the size limit.");
            line.Append(character[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }
}
