using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility;

internal static class Program
{
    internal const string InstanceName = "UniversalX86TuningUtility";
    internal const string ShowEventName = InstanceName + ".Show";
    internal const string CliExecutableName = "Universal X86 Tuning Utility CLI.exe";

    [STAThread]
    internal static int Main(string[] args)
    {
        if (args.Length == 0 && string.Equals(Path.GetFileName(Environment.ProcessPath), CliExecutableName, StringComparison.OrdinalIgnoreCase))
            args = new[] { "--help" };

        if (args.Length != 0)
            return AutomationCommandLine.Run(args).GetAwaiter().GetResult();

        using var instance = new Mutex(false, InstanceName);
        var wait = Stopwatch.StartNew();
        while (!TryAcquire(instance, 100))
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
                return 0;
            }
            catch (WaitHandleCannotBeOpenedException) when (wait.Elapsed < TimeSpan.FromSeconds(20))
            {
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                string language;
                try { language = Properties.Settings.Default.Language; }
                catch (System.Configuration.ConfigurationErrorsException) { language = Thread.CurrentThread.CurrentUICulture.Name; }
                LocalizationService.SetCulture(language, false);
                MessageBox.Show(LocalizationService.Get("UXTU is busy. Try again shortly."));
                return 1;
            }
        }

        try
        {
            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    internal static bool TryAcquire(Mutex mutex, int milliseconds = 0)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }
}
