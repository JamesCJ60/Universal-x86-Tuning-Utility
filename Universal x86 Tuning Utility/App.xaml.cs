using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using RyzenSmu;
using Serilog;
using Serilog.Sinks.SystemConsole.Themes;
using System;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Policy;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
//using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Scripts.ASUS;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using Universal_x86_Tuning_Utility.Services;
using Universal_x86_Tuning_Utility.Services.Performance;
using Universal_x86_Tuning_Utility.Views.Pages;
using Universal_x86_Tuning_Utility.Views.Windows;
using Wpf.Ui;
using Wpf.Ui.Abstractions;

namespace Universal_x86_Tuning_Utility
{
    public partial class App
    {
        // The.NET Generic Host provides dependency injection, configuration, logging, and other services.
        // https://docs.microsoft.com/dotnet/core/extensions/generic-host
        // https://docs.microsoft.com/dotnet/core/extensions/dependency-injection
        // https://docs.microsoft.com/dotnet/core/extensions/configuration
        // https://docs.microsoft.com/dotnet/core/extensions/logging
        private static IHost _host;

        public static ASUSWmi wmi;
        public static XgMobileConnectionService xgMobileConnectionService;
        private static ILogger<App>? _logger;
        //public static Mem_Timings memTimings = new Mem_Timings();

        /// <summary>
        /// Gets registered service.
        /// </summary>
        /// <typeparam name="T">Type of the service to get.</typeparam>
        /// <returns>Instance of the service or <see langword="null"/>.</returns>
        public static T GetService<T>()
            where T : class
        {
            return _host.Services.GetService(typeof(T)) as T;
        }

        public static string version { get; } = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        private static readonly UpdateManager.ReleaseVersion Release = UpdateManager.ReleaseVersion.Parse(version)
            ?? throw new InvalidOperationException("The application version is invalid.");
        public static string VersionNumber => version.Split('-', '+')[0];
        public static string ReleaseChannel => Release.Channel;
        public static string ReleaseDetail => Release.ChannelDetail;
        private AutomationPipe? _automationPipe;
        private GameBarService? _gameBar;

        public static readonly string LOGS_FOLDER = ".\\logs\\";

        public static string product = "";
        public static Task DisplaySetupTask { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Occurs when the application is loading.
        /// </summary>
        private async void OnStartup(object sender, StartupEventArgs e)
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.ControlledBy(Scripts.Misc.DiagnosticLogger.LevelSwitch)
                .WriteTo.Console(theme: AnsiConsoleTheme.Code, applyThemeToRedirectedOutput: true)
                .WriteTo.File(LOGS_FOLDER + "uxtu_log.txt",
                    fileSizeLimitBytes: 8 * 1024 * 1024, // 8MB
                    rollingInterval: RollingInterval.Day
                )
                .CreateLogger();

            try
            {
                try
                {
                    Settings.Default.UpgradeIfRequired();
                }
                catch (Exception ex) when (ex is ConfigurationErrorsException or IOException or UnauthorizedAccessException)
                {
                    Log.Error(ex, "Failed to update settings on startup");
                }
                LocalizationService.Initialize(Settings.Default.Language);
                if (!Settings.Default.isStartAdpative && Settings.Default.isAdaptiveModeRunning)
                    Settings.Default.isAdaptiveModeRunning = false;
                Scripts.Misc.DiagnosticLogger.ApplySettingsLevel();
            }
            catch (ConfigurationErrorsException ex)
            {
                HandleSettingsError(ex);
                return;
            }

            if (!IsVcRedistInstalled("x64") && !IsVcRedistInstalled("x86"))
            {
                var downloadVcRedist = MessageBox.Show(LocalizationService.Get("Microsoft Visual C++ Redistributable is not installed.\nWould you like to download it now?"),
                    LocalizationService.Get("Missing VC Redistributable"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (downloadVcRedist == MessageBoxResult.Yes)
                {
                    Process.Start(
                        new ProcessStartInfo("https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist")
                            { UseShellExecute = true });
                }

                Shutdown();
                return;
            }

            try
            {
                try
                {
                    product = GetSystemInfo.Product;
                    DisplaySetupTask = Task.Run(() =>
                    {
                        try
                        {
                            Display.setUpLists();
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Error(ex, "Failed to setup display refresh rates");
                        }
                    });
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "Failed to setup product and display refresh rates");
                }

                _host = Host
                    .CreateDefaultBuilder()
                    .ConfigureAppConfiguration(c =>
                    {
                        c.SetBasePath(AppContext.BaseDirectory);
                    })
                    .ConfigureLogging(logging =>
                    {
                        logging.ClearProviders();
                        logging.AddSerilog();
                    })
                    .ConfigureServices((context, services) =>
                    {
                        // App Host
                        services.AddHostedService<ApplicationHostService>();

                        // Page resolver service
                        services.AddSingleton<INavigationViewPageProvider, PageService>();

                        try
                        {
                            Settings.Default.isASUS = false;
                            Settings.Default.Save();

                            if (product.Contains("ROG") || product.Contains("TUF") || product.Contains("Ally") ||
                                product.Contains("Flow") || product.ToLower().Contains("vivobook") ||
                                product.ToLower().Contains("zenbook"))
                            {
                                wmi = new ASUSWmi();

                                services.AddSingleton(wmi);
                                services.AddSingleton<XgMobileConnectionService>();

                                Settings.Default.isASUS = true;
                                Settings.Default.Save();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Error(ex, "Failed to setup ASUS WMI services");
                        }

                        // Theme manipulation
                        services.AddSingleton<IThemeService, ThemeService>();

                        // TaskBar manipulation
                        services.AddSingleton<ITaskBarService, TaskBarService>();

                        // Service containing navigation, same as INavigationWindow... but without window
                        services.AddSingleton<INavigationService, NavigationService>();

                        services.AddSingleton<IHardwareMonitoringService, HardwareMonitoringService>();
                        services.AddSingleton<GpuInventoryService>();
                        services.AddSingleton<IFpsMonitoringService, FpsMonitoringService>();
                        services.AddSingleton<OverlaySettingsStore>();
                        services.AddSingleton<OverlayManagerService>();
                        services.AddHostedService(provider => provider.GetRequiredService<OverlayManagerService>());
                        services.AddHostedService<GamePerformanceTrackingService>();

                        // Main window with navigation
                        services.AddScoped<INavigationWindow, Views.Windows.MainWindow>();
                        services.AddScoped<ViewModels.MainWindowViewModel>();

                        // Views and ViewModels
                        services.AddSingleton<ApplicationExitService>();
                        services.AddSingleton<IPresetApplicationService, PresetApplicationService>();
                        services.AddSingleton<IUserInteractionService, UserInteractionService>();
                        services.AddSingleton<IPresetCatalogService, PresetCatalogService>();
                        services.AddSingleton<ViewModels.AutomationsViewModel>();
                        services.AddSingleton<ViewModels.AdaptiveViewModel>();
                        services.AddSingleton<ViewModels.PremadePresetsViewModel>();
                        services.AddSingleton<ViewModels.FanControlViewModel>();
                        services.AddSingleton<IFanControlService, FanControlService>();
                        services.AddSingleton<ISettingsActionsService, SettingsActionsService>();
                        services.AddSingleton<ISystemInformationService, SystemInformationService>();
                        services.AddSingleton<ViewModels.SystemInfoViewModel>();
                        services.AddSingleton<IGameLibraryService, GameLibraryService>();
                        services.AddSingleton<ApplicationRuntimeService>();
                        services.AddSingleton<IGraphicsHardwareService, GraphicsHardwareService>();
                        services.AddSingleton<IPresetCommandBuilder, PresetCommandBuilder>();
                        services.AddSingleton<IAutomationSettings, AutomationSettings>();
                        services.AddSingleton<IAdaptiveSensorService, AdaptiveSensorService>();
                        services.AddSingleton<IAdaptiveControlService, AdaptiveControlService>();
                        services.AddScoped<Views.Pages.DashboardPage>();
                        services.AddScoped<ViewModels.DashboardViewModel>();
                        services.AddScoped<Views.Pages.CustomPresets>();
                        services.AddScoped<Views.Pages.Premade>();
                        services.AddScoped<Views.Pages.Adaptive>();
                        services.AddScoped<Views.Pages.Automations>();
                        services.AddScoped<Views.Pages.FanControl>();
                        services.AddScoped<Views.Pages.SystemInfo>();
                        services.AddScoped<ViewModels.GamesViewModel>();
                        services.AddScoped<Views.Pages.Games>();
                        services.AddScoped<ViewModels.CustomPresetsViewModel>();
                        services.AddScoped<Views.Pages.DataPage>();
                        services.AddScoped<ViewModels.DataViewModel>();
                        services.AddScoped<Views.Pages.SettingsPage>();
                        services.AddScoped<ViewModels.SettingsViewModel>();
                        services.AddScoped<Views.Pages.OverlaySettingsPage>();

                        // Configuration
                        services.Configure<AppConfig>(context.Configuration.GetSection(nameof(AppConfig)));
                    }).Build();

                _logger = _host.Services.GetRequiredService<ILogger<App>>();

                _ = Tablet.TabletDevices;
                var firstBoot = Settings.Default.FirstBoot;

                StartSingleInstanceListener();

                if (File.Exists("C:\\Universal.x86.Tuning.Utility.V2.msi"))
                    File.Delete("C:\\Universal.x86.Tuning.Utility.V2.msi");

                if (File.Exists("C:\\Universal.x86.Tuning.Utility.msi"))
                    File.Delete("C:\\Universal.x86.Tuning.Utility.msi");

                Family.setCpuFamily();

                string path = AppContext.BaseDirectory;

                if (firstBoot || Settings.Default.Path != path)
                {
                    Settings.Default.Path = path;
                    Settings.Default.FirstBoot = false;
                    Settings.Default.Save();

                    _ = Task.Run(() => UnblockFilesInDirectory(path));
                }

                AutomationCommands.RestoreLastApplied();
                await _host.StartAsync();
                _automationPipe = new AutomationPipe(Dispatcher);
                _gameBar = new GameBarService(Dispatcher);
                _ = RunPostStartupTasksAsync();
            }
            catch (Exception ex)
            {
                Log.Logger.Fatal(ex, "Failed to build and start a host");
                MessageBox.Show(ex.Message);
            }
        }

        private void HandleSettingsError(ConfigurationErrorsException ex)
        {
            Log.Error(ex, "Unable to read the application settings");
            if (Application.Current != null && !string.IsNullOrEmpty(System.Globalization.CultureInfo.CurrentUICulture.Name))
                LocalizationService.SetCulture(System.Globalization.CultureInfo.CurrentUICulture.Name, false);
            string message = ex.Message;
            for (Exception? cause = ex; cause != null; cause = cause.InnerException)
            {
                if (cause is not ConfigurationErrorsException error ||
                    !string.Equals(Path.GetFileName(error.Filename), "user.config", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(error.Filename))
                    continue;

                string backup = $"{error.Filename}.{Guid.NewGuid():N}.bak";
                try
                {
                    File.Move(error.Filename, backup);
                    message = LocalizationService.Format("The settings could not be read. Open the application again to recreate them. The original file is at {0}.", backup);
                }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                {
                    Log.Error(moveError, "Unable to preserve the damaged settings file");
                    message = LocalizationService.Format("The settings could not be read. Rename {0} and open the application again.", error.Filename);
                }
                break;
            }
            MessageBox.Show(message, LocalizationService.Get("Unable to load settings"), MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
        }

        private async Task RunPostStartupTasksAsync()
        {
            try
            {
                if (Settings.Default.UpdateCheck)
                    CheckForUpdate();

                if (await Task.Run(PawnIoDetectionService.ShouldOpenInstaller))
                    new InstallpawnIo().Show();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed during deferred update and PawnIO checks");
            }

            try
            {
                var gamesVisible = MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized } &&
                                   Views.Windows.MainWindow.IsPageSelected(typeof(Games));
                if (!gamesVisible)
                    await GetService<IGameLibraryService>().RefreshAsync(checkPackages: false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to sync game library");
            }
        }

        private EventWaitHandle? _showEvent;
        private RegisteredWaitHandle? _showRegistration;

        private void StartSingleInstanceListener()
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            _showRegistration = ThreadPool.RegisterWaitForSingleObject(_showEvent,
                (_, _) => Dispatcher.BeginInvoke(new Action(BringMainWindowToFront)), null, Timeout.Infinite, false);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _showRegistration?.Unregister(null);
            _showEvent?.Dispose();
            _automationPipe?.Dispose();
            _gameBar?.Dispose();
            base.OnExit(e);
        }

        private void BringMainWindowToFront()
        {
            var window = Application.Current.MainWindow;
            if (window == null) return;

            if (!window.IsVisible)
                window.Show();

            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            window.UpdateLayout();

            var screen = System.Windows.Forms.Screen.FromHandle(
                new WindowInteropHelper(window).Handle);

            var workingArea = screen.WorkingArea;

            double minWidth = window.MinWidth > 0 ? window.MinWidth : 980;
            double minHeight = window.MinHeight > 0 ? window.MinHeight : 420;

            window.Width = Math.Max(window.Width, minWidth);
            window.Height = Math.Max(window.Height, minHeight);

            window.Width = Math.Min(window.Width, workingArea.Width);
            window.Height = Math.Min(window.Height, workingArea.Height);

            window.Left = workingArea.Left +
                (workingArea.Width - window.Width) / 2;

            window.Top = workingArea.Top +
                (workingArea.Height - window.Height) / 2;

            window.Activate();

            window.Topmost = true;
            window.Topmost = false;

            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
                SetForegroundWindow(handle);
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public static async void CheckForUpdate()
        {
            try
            {
                var includePreReleases = Settings.Default.IncludePreReleases;
                var updateManager = new UpdateManager(
                    "JamesCJ60", "Universal-x86-Tuning-Utility", version,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UXTU", "Updates"),
                    includePreReleases);

                if (await updateManager.IsUpdateAvailable() &&
                    includePreReleases == Settings.Default.IncludePreReleases)
                    ToastNotification.ShowToastNotification("New Update Available!",
                        "Head to the settings menu to easily download the new Universal x86 Tuning Utility update!");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to check GitHub for updates");
            }
        }

        private bool IsVcRedistInstalled(string arch)
        {
            var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(
                $@"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\{arch}");
            if (key == null) return false;

            return key.GetValue("Installed") is int i && i == 1;
        }

        internal Task StopAutomationAsync() => Task.WhenAll(_automationPipe?.StopAsync() ?? Task.CompletedTask,
            _gameBar?.StopAsync() ?? Task.CompletedTask);

        private async void OnExit(object sender, ExitEventArgs e)
        {
            if (_host == null) return;
            if (Family.UsesSmu) SMUCommands.RyzenAccess.Deinitialize();
            else if (Family.TYPE == Family.ProcessorType.Intel) Intel_Management.Deinitialize();

            await _host.StopAsync();

            _host.Dispose();

        }

        /// <summary>
        /// Occurs when an exception is thrown by an application but not handled.
        /// </summary>
        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // For more info see https://docs.microsoft.com/en-us/dotnet/api/system.windows.application.dispatcherunhandledexception?view=windowsdesktop-6.0
            _logger?.LogCritical(e.Exception, "Unhandled dispatcher exception");
        }

        private static void UnblockFilesInDirectory(string directoryPath)
        {
            try
            {
                Parallel.ForEach(Directory.GetFiles(directoryPath), UnblockFile);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to unblock files in {Directory}", directoryPath);
            }
        }

        static void UnblockFile(string filePath)
        {
            ProcessStartInfo processInfo = new ProcessStartInfo();
            processInfo.FileName = "powershell.exe";
            processInfo.Arguments = $"Unblock-File -Path \"{filePath}\"";
            processInfo.UseShellExecute = false;
            processInfo.CreateNoWindow = true;
            processInfo.RedirectStandardOutput = true;

            using (Process process = new Process())
            {
                try
                {
                    process.StartInfo = processInfo;
                    process.Start();
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }
}
