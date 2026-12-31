using Accord.Math.Distances;
using DuoVia.FuzzyStrings;
using GameLib.Plugin.RiotGames.Model;
using Gma.System.MouseKeyHook;
using HidSharp.Utility;
using Microsoft.Win32;
using RyzenSmu;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;
using Universal_x86_Tuning_Utility.Scripts.Misc;

using Universal_x86_Tuning_Utility.Services;
using Wpf.Ui.Controls;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using static Universal_x86_Tuning_Utility.Scripts.Game_Manager;
using Application = System.Windows.Application;
using MessageBox = System.Windows.Forms.MessageBox;
using Settings = Universal_x86_Tuning_Utility.Properties.Settings;

namespace Universal_x86_Tuning_Utility.Views.Windows
{
    public partial class MainWindow : INavigationWindow
    {
        public ViewModels.MainWindowViewModel ViewModel { get; set; }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint window);

        private readonly OverlayManagerService _overlay;
        private SuperResolutionService? _superResolution;
        private readonly ApplicationRuntimeService _runtime;
        private readonly ApplicationExitService _exit;
        private readonly ControllerNavigation _controller;
        private bool _forceClose, _closing, _shutdownComplete;
        public static bool isMini { get; private set; }
        public static NavigationView _mainWindowNav;
        private static INavigationService _navigationService;
        private bool _isTrayPresetApplying;
        private TrayIcon? _tray;
        public static bool IsPageSelected(Type pageType) =>
            _mainWindowNav?.SelectedItem is INavigationViewItem item && item.TargetPageType == pageType;

        public MainWindow(ViewModels.MainWindowViewModel viewModel, INavigationViewPageProvider pageProvider, INavigationService navigationService, ApplicationRuntimeService runtime,
            ApplicationExitService exit, OverlayManagerService overlay)
        {
            _overlay = overlay;
            _runtime = runtime;
            _exit = exit;
            _exit.ExitRequested += OnExitRequested;
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();

            _navigationService = navigationService;
            _mainWindowNav = RootNavigation;

            SetupNavigationService(pageProvider);
            _controller = new ControllerNavigation(this, RootNavigation, tbMain.TrailingContent as FrameworkElement);

            SetupUI();
            var startupState = Settings.Default.StartupWindowState;
            if (startupState == WindowState.Minimized)
            {
                ShowActivated = false;
                Opacity = 0;
            }
            else if (startupState == WindowState.Maximized)
            {
                if (Settings.Default.StartMaximised == null) MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
                WindowState = WindowState.Maximized;
            }
            LastAppliedSettingsService.Changed += OnLastAppliedSettingsChanged;
        }

        private void SetupNavigationService(INavigationViewPageProvider pageProvider)
        {
            _navigationService.SetNavigationControl(RootNavigation);
            RootNavigation.SetPageProviderService(pageProvider);
        }

        private void SetupUI()
        {
            tbMain.Title = $"Universal x86 Tuning Utility - {Family.CPUName}";
            miPremadePresets.Visibility = Visibility.Visible;
            Wpf.Ui.Appearance.SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
        }

        #region INavigationWindow Methods

        public INavigationView GetNavigation() => RootNavigation;

        public bool Navigate(Type pageType) => RootNavigation.Navigate(pageType);

        public void SetPageService(INavigationViewPageProvider pageProvider) => RootNavigation.SetPageProviderService(pageProvider);

        public void SetServiceProvider(IServiceProvider serviceProvider)
        {
            if (serviceProvider.GetService(typeof(INavigationViewPageProvider)) is INavigationViewPageProvider pageProvider)
                SetPageService(pageProvider);
        }

        public void ShowWindow() => Show();

        public void CloseWindow() => Close();

        #endregion

        protected override void OnClosed(EventArgs e)
        {
            _controller.Dispose();
            LastAppliedSettingsService.Changed -= OnLastAppliedSettingsChanged;
            _tray?.Dispose();
            base.OnClosed(e);
            Application.Current.Shutdown();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _superResolution = new SuperResolutionService(source, _overlay);
            _tray = new TrayIcon(source, ToggleTrayWindow, OpenTrayMenu);
            _tray.RegistrationChanged += UpdateTrayVisibility;
        }

        private void UiWindow_StateChanged(object sender, EventArgs e)
        {
            isMini = WindowState == WindowState.Minimized;
            UpdateTrayVisibility();
        }

        private void UpdateTrayVisibility()
        {
            if (WindowState != WindowState.Minimized || _closing) return;
            if (_tray?.IsRegistered == true)
                Hide();
            else if (!IsVisible)
                Show();
        }

        private void ToggleTrayWindow()
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                WindowState = WindowState.Minimized;
                return;
            }

            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        private void OpenTrayMenu()
        {
            TrayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            TrayMenu.IsOpen = true;
            if (PresentationSource.FromVisual(TrayMenu) is HwndSource popup)
                SetForegroundWindow(popup.Handle);
        }

        private void TraySubmenu_Loaded(object sender, RoutedEventArgs e)
        {
            var item = (System.Windows.Controls.MenuItem)sender;
            item.ApplyTemplate();
            if (item.Template?.FindName("Popup", item) is not Popup popup) return;

            var margin = (item.Template.FindName("SubmenuBorder", item) as FrameworkElement)?.Margin ?? default;
            popup.PlacementTarget = item;
            popup.HorizontalOffset = 0;
            popup.VerticalOffset = 0;
            popup.CustomPopupPlacementCallback = (size, target, _) => new[]
            {
                new CustomPopupPlacement(new Point(margin.Right - size.Width, -margin.Top), PopupPrimaryAxis.Vertical),
                new CustomPopupPlacement(new Point(target.Width - margin.Left, -margin.Top), PopupPrimaryAxis.Vertical)
            };
            popup.Placement = PlacementMode.Custom;
        }

        private async void TrayPremadePresets_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            await Task.Run(PremadePresets.SetPremadePresets);
            RefreshTrayPremadePresetChecks();
        }

        private async void TrayPremadePreset_Click(object sender, RoutedEventArgs e)
        {
            if (_isTrayPresetApplying || sender is not System.Windows.Controls.MenuItem { Tag: string presetId })
            {
                return;
            }

            _isTrayPresetApplying = true;
            try
            {
                await Task.Run(PremadePresets.SetPremadePresets);

                var selection = presetId switch
                {
                    "eco" => (0, PremadePresets.EcoPreset, "Eco Preset", "Eco Preset Applied!", "The eco premade power preset has been applied!"),
                    "balanced" => (1, PremadePresets.BalPreset, "Balanced Preset", "Balanced Preset Applied!", "The balanced premade power preset has been applied!"),
                    "performance" => (2, PremadePresets.PerformancePreset, "Performance Preset", "Performance Preset Applied!", "The performance premade power preset has been applied!"),
                    "extreme" => (3, PremadePresets.ExtremePreset, "Extreme Preset", "Extreme Preset Applied!", "The extreme premade power preset has been applied!"),
                    _ => (-1, string.Empty, string.Empty, string.Empty, string.Empty)
                };

                if (selection.Item1 < 0 || string.IsNullOrWhiteSpace(selection.Item2))
                {
                    return;
                }

                await RyzenAdj_To_UXTU.TranslateAsync(selection.Item2, appliedName: selection.Item3, localizeAppliedName: true);
                Settings.Default.CommandString = selection.Item2;
                Settings.Default.premadePreset = selection.Item1;
                Settings.Default.Save();
                ToastNotification.ShowToastNotification(selection.Item4, selection.Item5);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to apply a premade preset from the tray menu");
            }
            finally
            {
                RefreshTrayPremadePresetChecks();
                _isTrayPresetApplying = false;
            }
        }

        private void TrayMenu_Opened(object sender, RoutedEventArgs e)
        {
            miCustomPresets.Items.Clear();
            try
            {
                var manager = CreateCustomPresetManager();
                var names = manager.GetPresetNames()
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();

                if (names.Length == 0)
                {
                    AddEmptyTrayPresetItem();
                    return;
                }

                foreach (var name in names)
                {
                    var item = new System.Windows.Controls.MenuItem
                    {
                        Tag = name
                    };
                    item.SetBinding(System.Windows.Controls.HeaderedItemsControl.HeaderProperty, new System.Windows.Data.Binding { Source = name });
                    item.Click += TrayCustomPreset_Click;
                    miCustomPresets.Items.Add(item);
                }
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to populate custom presets in the tray menu");
                AddEmptyTrayPresetItem();
            }
        }

        private void AddEmptyTrayPresetItem()
        {
            var item = new System.Windows.Controls.MenuItem { IsEnabled = false };
            item.SetBinding(System.Windows.Controls.HeaderedItemsControl.HeaderProperty, new LocaliseExtension { Key = "No custom presets found" }.CreateBinding());
            miCustomPresets.Items.Add(item);
        }

        private async void TrayCustomPreset_Click(object sender, RoutedEventArgs e)
        {
            if (_isTrayPresetApplying || sender is not System.Windows.Controls.MenuItem { Tag: string presetName })
            {
                return;
            }

            _isTrayPresetApplying = true;
            try
            {
                var preset = CreateCustomPresetManager().GetPreset(presetName);
                if (preset == null)
                {
                    return;
                }

                var command = PresetCatalogService.GetCustomCommands(preset);
                if (!string.IsNullOrWhiteSpace(command))
                {
                    if (Family.IsSmu8 || Family.IsZen && preset.IsAmdOC)
                        await RyzenAdj_To_UXTU.TranslateHardwarePresetAsync(command, presetName);
                    else
                        await RyzenAdj_To_UXTU.TranslateAsync(command, appliedName: presetName);
                    ToastNotification.ShowToastNotification("Preset Applied", "Your custom preset settings have been applied!");
                }

                Settings.Default.cstmPreset = presetName;
                Settings.Default.CommandString = command;
                Settings.Default.premadePreset = -1;
                if (string.IsNullOrWhiteSpace(command)) LastAppliedSettingsService.ClearPremade();
                Settings.Default.Save();
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to apply a custom preset from the tray menu");
            }
            finally
            {
                RefreshTrayPremadePresetChecks();
                _isTrayPresetApplying = false;
            }
        }

        private static PresetManager CreateCustomPresetManager() =>
            new(System.IO.Path.Combine(Settings.Default.Path, PresetCatalogService.CustomPresetFileName));

        private void OnLastAppliedSettingsChanged(object? sender, EventArgs e)
        {
            if (LastAppliedSettingsService.Current?.FromAutomation == true)
                RefreshTrayPremadePresetChecks();
        }

        private void RefreshTrayPremadePresetChecks()
        {
            if (LastAppliedSettingsService.Current?.FromAutomation == true)
            {
                miTrayEcoPreset.IsChecked = Settings.Default.premadePreset == 0;
                miTrayBalancedPreset.IsChecked = Settings.Default.premadePreset == 1;
                miTrayPerformancePreset.IsChecked = Settings.Default.premadePreset == 2;
                miTrayExtremePreset.IsChecked = Settings.Default.premadePreset == 3;
                return;
            }

            var command = Settings.Default.CommandString;
            miTrayEcoPreset.IsChecked = !string.IsNullOrWhiteSpace(PremadePresets.EcoPreset) && string.Equals(command, PremadePresets.EcoPreset, StringComparison.Ordinal);
            miTrayBalancedPreset.IsChecked = !string.IsNullOrWhiteSpace(PremadePresets.BalPreset) && string.Equals(command, PremadePresets.BalPreset, StringComparison.Ordinal);
            miTrayPerformancePreset.IsChecked = !string.IsNullOrWhiteSpace(PremadePresets.PerformancePreset) && string.Equals(command, PremadePresets.PerformancePreset, StringComparison.Ordinal);
            miTrayExtremePreset.IsChecked = !string.IsNullOrWhiteSpace(PremadePresets.ExtremePreset) && string.Equals(command, PremadePresets.ExtremePreset, StringComparison.Ordinal);
        }

        private void OnExitRequested() { _forceClose = true; Close(); }
        private void miClose_Click(object sender, RoutedEventArgs e) => OnExitRequested();
        private async void UiWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_shutdownComplete) return;
            e.Cancel = true;
            if (!_forceClose && Settings.Default.MinimizeClose) { WindowState = WindowState.Minimized; return; }
            if (_closing) return;
            _closing = true;
            try
            {
                if (_superResolution != null) await _superResolution.DisposeAsync();
                await ((App)Application.Current).StopAutomationAsync();
                await _runtime.StopAsync();
                await ViewModels.PageViewModel.StopAllAsync();
                Settings.Default.isAdaptiveModeRunning = false;
                Settings.Default.Save();
                _exit.ExitRequested -= OnExitRequested;
                _exit.CompleteExit();
            }
            catch (Exception error) { DiagnosticLogger.LogError(error, "Failed during shutdown"); }
            finally { _shutdownComplete = true; Application.Current.Shutdown(); }
        }

        private async void mainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= mainWindow_Loaded;

            if (Settings.Default.StartMini)
            {
                WindowState = WindowState.Minimized;
            }

            _ = Task.Run(PremadePresets.SetPremadePresets);
            Opacity = 1;
            ShowActivated = true;

            bool startAdaptive = Settings.Default.OpenGamesOnStartup && Settings.Default.isStartAdpative;
            try
            {
                await _runtime.StartAsync();
                if (startAdaptive && !_closing && Settings.Default.isStartAdpative)
                    await App.GetService<ViewModels.AdaptiveViewModel>().EnsureInitialisedAsync();
            }
            catch (Exception error) { DiagnosticLogger.LogError(error, "Failed to start application runtime"); }
        }
    }
}
