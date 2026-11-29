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
using System.Net.NetworkInformation;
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

        public static string version = "26.3.2";
        private Mutex mutex;
        private const string MutexName = "UniversalX86TuningUtility";

        public static readonly string SCALE_MODELS_JSON_PATH = ".\\ScaleModels.json";
        public static readonly string LOGS_FOLDER = ".\\logs\\";

        public static string product = "";
        public static Task DisplaySetupTask { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Occurs when the application is loading.
        /// </summary>
        private async void OnStartup(object sender, StartupEventArgs e)
        {
            Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;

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
                LocalizationService.Initialize(Settings.Default.Language);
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
                        c.SetBasePath(Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location));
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
                bool firstBoot = false;
                try
                {
                    if (Settings.Default.SettingsUpgradeRequired)
                    {
                        try
                        {
                            Settings.Default.Upgrade();
                            Settings.Default.SettingsUpgradeRequired = false;
                            Settings.Default.Save();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to update settings on startup");
                        }
                    }

                    firstBoot = Settings.Default.FirstBoot;
                }
                catch (ConfigurationErrorsException ex)
                {
                    HandleSettingsError(ex);
                    return;
                }

                bool createdNew;
                mutex = new Mutex(true, MutexName, out createdNew);

                if (!createdNew)
                {
                    _logger.LogWarning("Another instance is already running. Signalling it to show.");

                    try
                    {
                        using var showEvent = EventWaitHandle.OpenExisting($"{MutexName}.Show");
                        showEvent.Set();
                    }
                    catch (WaitHandleCannotBeOpenedException)
                    {
                        _logger.LogWarning("Existing instance found, but show event not available.");
                    }

                    Shutdown();
                    return;
                } else StartSingleInstanceListener();

                if (File.Exists("C:\\Universal.x86.Tuning.Utility.V2.msi"))
                    File.Delete("C:\\Universal.x86.Tuning.Utility.V2.msi");

                if (File.Exists("C:\\Universal.x86.Tuning.Utility.msi"))
                    File.Delete("C:\\Universal.x86.Tuning.Utility.msi");

                Family.setCpuFamily();

                string path = System.Reflection.Assembly.GetEntryAssembly().Location;
                path = path.Replace("Universal x86 Tuning Utility.dll", null);

                if (firstBoot || Settings.Default.Path != path)
                {
                    Settings.Default.Path = path;
                    Settings.Default.FirstBoot = false;
                    Settings.Default.Save();

                    try
                    {
                        Task.Run(() => UnblockFilesInDirectory(path));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to unblock files in {dir} directory", path);
                    }
                }

                await _host.StartAsync();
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

                var isInternetAvailable = await Task.Run(IsInternetAvailable);
                if (isInternetAvailable && PawnIoDetectionService.ShouldOpenInstaller())
                    new InstallpawnIo().Show();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed during deferred update and PawnIO checks");
            }

            try
            {
                Game_Manager.installedGames = await Task.Run(() => Game_Manager.syncGame_Library());
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to sync game library");
            }
        }

        private EventWaitHandle? _showEvent;
        private CancellationTokenSource? _showListenerCts;

        private void StartSingleInstanceListener()
        {
            _showEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: $"{MutexName}.Show");

            _showListenerCts = new CancellationTokenSource();

            Task.Run(() =>
            {
                while (!_showListenerCts.IsCancellationRequested)
                {
                    _showEvent.WaitOne();
                    // Must switch to UI thread
                    Application.Current.Dispatcher.Invoke(BringMainWindowToFront);
                }
            });
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _showListenerCts?.Cancel();
            _showEvent?.Dispose();
            mutex?.Dispose();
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

        public static bool IsInternetAvailable()
        {
            try
            {
                using (var ping = new Ping())
                {
                    var result = ping.Send("8.8.8.8", 2000);
                    return result.Status == IPStatus.Success;
                }
            }
            catch
            {
                return false;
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

        /// <summary>
        /// Occurs when the application is closing.
        /// </summary>
        private async void OnExit(object sender, ExitEventArgs e)
        {
            if (_host == null) return;
            if (Family.TYPE != Family.ProcessorType.Intel) SMUCommands.RyzenAccess.Deinitialize();
            else Intel_Management.Deinitialize();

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

        static void UnblockFilesInDirectory(string directoryPath)
        {
            // Unblock files in the current directory
            Parallel.ForEach(Directory.GetFiles(directoryPath), filePath => { UnblockFile(filePath); });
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
