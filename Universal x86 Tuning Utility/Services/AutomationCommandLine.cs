using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RyzenSmu;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.ASUS;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;

internal static class AutomationCommandLine
{
    internal static async Task<int> Run(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        var json = args.Length != 0 && args[0] == "--json";
        if (json) args = args[1..];
        try
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;
            if (args.Length == 1 && args[0] == "--mcp" && !json) return await AutomationMcp.RunAsync().ConfigureAwait(false);

            var request = AutomationRequest.Parse(args);
            if (request.Kind == AutomationKind.Help)
                return Write(new AutomationResult(0, AutomationRequest.HelpText), json);
            if (request.Kind != AutomationKind.Apply)
                return Write(AutomationCommands.Read(request), json);
            if (!AutomationPipe.IsAdministrator())
                return Write(AutomationResult.Fail(3, "Run tuning commands from an elevated terminal."), json);

            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                using (var instance = new Mutex(false, Program.InstanceName))
                {
                    if (Program.TryAcquire(instance))
                    {
                        try
                        {
                            var output = Console.Out;
                            AutomationResult result;
                            try
                            {
                                Console.SetOut(Console.Error);
                                result = ApplyHeadless(args);
                            }
                            finally { Console.SetOut(output); }
                            return Write(result, json);
                        }
                        finally { instance.ReleaseMutex(); }
                    }
                }

                var response = await AutomationPipe.TrySendAsync(args).ConfigureAwait(false);
                if (response != null) return Write(response, json);
            }
            return Write(AutomationResult.Fail(5, "UXTU is busy or is running in a different user session."), json);
        }
        catch (ArgumentException ex) { return Write(AutomationResult.Fail(2, ex.Message), json); }
        catch (UnauthorizedAccessException) { return Write(AutomationResult.Fail(3, "Access denied. Use the same elevated Windows account as UXTU."), json); }
        catch (OperationCanceledException) { return Write(AutomationResult.Fail(5, "UXTU did not confirm the result in time. Check its last-used settings before retrying."), json); }
        catch (Exception ex) { return Write(AutomationResult.Fail(1, ex.Message), json); }
    }

    private static AutomationResult ApplyHeadless(string[] args)
    {
        if (Settings.Default.SettingsUpgradeRequired)
        {
            Settings.Default.Upgrade();
            Settings.Default.SettingsUpgradeRequired = false;
            Settings.Default.Save();
        }

        Family.setCpuFamily();
        try
        {
            return AutomationCommands.ExecuteAsync(args, name =>
            {
                if (name is "ASUS-Eco" or "ASUS-Power")
                {
                    App.product = GetSystemInfo.Product;
                    if (App.wmi == null && AutomationCommands.IsAsusProduct(App.product))
                        App.wmi = new ASUSWmi();
                }
            }).GetAwaiter().GetResult();
        }
        finally
        {
            if (Family.TYPE == Family.ProcessorType.Intel) Intel_Management.Deinitialize();
            else SMUCommands.RyzenAccess.Deinitialize();
        }
    }

    private static int Write(AutomationResult result, bool json)
    {
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        else
        {
            if (result.Message.Length != 0)
                (result.ExitCode == 0 ? Console.Out : Console.Error).WriteLine(result.Message);
            foreach (var item in result.Items ?? Array.Empty<string>()) Console.WriteLine(item);
            foreach (var warning in result.Warnings ?? Array.Empty<string>()) Console.Error.WriteLine(warning);
        }
        return result.ExitCode;
    }
}
