using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Services;
using Wpf.Ui.Controls;

namespace Universal_x86_Tuning_Utility.Views.Windows
{
    public partial class InstallpawnIo : FluentWindow
    {
        private const int RebootRequired = 3010;
        private const int RebootInitiated = 1641;
        private const string PawnIoInstallerUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

        private readonly string _installerPath = Path.Combine(
            Path.GetTempPath(),
            $"UXTU-PawnIO-{Guid.NewGuid():N}",
            "PawnIO_setup.exe");

        private readonly DispatcherTimer _progressBarTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };

        private bool _installFinished;
        private readonly ControllerNavigation _controller;

        public InstallpawnIo()
        {
            InitializeComponent();
            _controller = new ControllerNavigation(this);

            ToggleButton.Content = LocalizationService.Get("Install Driver");
            CloseButton.Content = LocalizationService.Get("Cancel");
        }

        protected override void OnClosed(EventArgs e)
        {
            _controller.Dispose();
            _progressBarTimer.Stop();
            _progressBarTimer.Tick -= ProgressBarTimer_Tick;

            base.OnClosed(e);
        }

        private async void btn1_Click(object sender, RoutedEventArgs e)
        {
            await InstallPawnIoAsync();
        }

        private void btn2_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async Task InstallPawnIoAsync()
        {
            try
            {
                ToggleButton.Visibility = Visibility.Collapsed;
                CloseButton.IsEnabled = false;

                pbStatus.Value = 0;
                pbStatus.Visibility = Visibility.Visible;

                _installFinished = false;
                _progressBarTimer.Tick -= ProgressBarTimer_Tick;
                _progressBarTimer.Tick += ProgressBarTimer_Tick;
                _progressBarTimer.Start();

                if (!IsRunningAsAdministrator())
                {
                    tbxInfo.Text = LocalizationService.Get(
                        "Administrator permission is required to install the PawnIO driver.\n\n" +
                        "Please approve the Windows security prompt to continue.");
                }
                else
                {
                    tbxInfo.Text = LocalizationService.Get("Downloading the PawnIO driver installer...");
                }

                await DownloadPawnIoInstallerAsync();

                tbxInfo.Text = LocalizationService.Get("Installing the PawnIO driver silently. Please wait...");

                int exitCode = await RunPawnIoInstallerSilentAsync();

                _installFinished = true;

                var status = await Task.Run(PawnIoDetectionService.GetStatus);
                Serilog.Log.Information("PawnIO installer exit code {ExitCode}, device status {Status}", exitCode, status);
                FinishProgress(GetInstallationMessage(exitCode, status));
                if (status == PawnIoDetectionResult.NotFound && exitCode is not (RebootRequired or RebootInitiated))
                    ToggleButton.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                _installFinished = true;
                Serilog.Log.Error(ex, "PawnIO installation failed");
                FinishProgress(LocalizationService.Format("PawnIO driver installation failed.\n\n{0}", ex.Message));
                ToggleButton.Visibility = Visibility.Visible;
            }
            finally
            {
                DeletePawnIoInstaller();
            }
        }

        private static string GetInstallationMessage(int exitCode, PawnIoDetectionResult status)
        {
            if (exitCode is RebootRequired or RebootInitiated)
                return LocalizationService.Get("PawnIO was installed successfully. Restart Windows to complete the installation.");

            if (exitCode != 0)
                return LocalizationService.Format(
                    "PawnIO installer exited with code {0}.\n\nThe driver may not have installed correctly. Please try again, or run the installer manually as administrator.", exitCode);

            if (status != PawnIoDetectionResult.Available)
                return LocalizationService.Get("PawnIO setup finished, but the driver is unavailable. Restart Windows. If the problem persists, check PawnIO in Device Manager.");

            return LocalizationService.Get(
                "PawnIO driver installation completed successfully.\n\n" +
                "You may need to restart the application, or Windows, before all hardware sensors and controls become available.");
        }

        private async Task DownloadPawnIoInstallerAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_installerPath)!);

            using HttpClient client = new()
            {
                Timeout = TimeSpan.FromMinutes(5)
            };

            using HttpResponseMessage response = await client.GetAsync(PawnIoInstallerUrl);
            response.EnsureSuccessStatusCode();

            await using FileStream fileStream = new(
                _installerPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);

            await response.Content.CopyToAsync(fileStream);
        }

        private void DeletePawnIoInstaller()
        {
            try
            {
                if (File.Exists(_installerPath))
                {
                    File.Delete(_installerPath);
                }

                string? installerDirectory = Path.GetDirectoryName(_installerPath);

                if (!string.IsNullOrWhiteSpace(installerDirectory) &&
                    Directory.Exists(installerDirectory) &&
                    Directory.GetFiles(installerDirectory).Length == 0 &&
                    Directory.GetDirectories(installerDirectory).Length == 0)
                {
                    Directory.Delete(installerDirectory);
                }
            }
            catch
            {

            }
        }

        private async Task<int> RunPawnIoInstallerSilentAsync()
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _installerPath,
                    Arguments = "-install -silent",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            process.Start();
            await process.WaitForExitAsync();
            return process.ExitCode;
        }

        private void ProgressBarTimer_Tick(object? sender, EventArgs e)
        {
            if (!_installFinished)
            {
                pbStatus.Value = pbStatus.Value < 88
                    ? pbStatus.Value + 1
                    : 88;

                return;
            }

            pbStatus.Value += 5;

            if (pbStatus.Value >= 100)
            {
                pbStatus.Value = 100;
                _progressBarTimer.Stop();
            }
        }

        private void FinishProgress(string message)
        {
            Dispatcher.Invoke(() =>
            {
                pbStatus.Value = 100;
                _progressBarTimer.Stop();

                tbxInfo.Text = message;

                CloseButton.Content = LocalizationService.Get("Close");
                CloseButton.IsEnabled = true;
            });
        }

        private static bool IsRunningAsAdministrator()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);

            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
