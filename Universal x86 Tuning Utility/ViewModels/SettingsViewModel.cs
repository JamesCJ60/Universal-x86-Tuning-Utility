using System;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility.ViewModels;

public partial class SettingsViewModel : PageViewModel
{
    private readonly ISettingsActionsService _actions;
    private readonly IUserInteractionService _interaction;
    private bool _loading = true;
    private int _updateCheck;
    [ObservableProperty] private bool _startOnBoot;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartMinimised), nameof(StartMaximised))]
    private WindowState _startupWindowState;
    [ObservableProperty] private bool _openGamesOnStartup;
    [ObservableProperty] private bool _minimiseOnClose;
    [ObservableProperty] private bool _applyOnStart;
    [ObservableProperty] private bool _autoReapply;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReapplyUnit))] private double _reapplyInterval = 1;
    public string ReapplyUnit => ReapplyInterval == 1 ? "second" : "seconds";
    [ObservableProperty] private bool _checkUpdates;
    [ObservableProperty] private bool _startAdaptive;
    [ObservableProperty] private bool _trackGames;
    [ObservableProperty] private string _updateMessage = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))] private bool _canCheckForUpdates = true;
    [ObservableProperty] private Visibility _downloadVisibility = Visibility.Collapsed;
    [ObservableProperty] private Wpf.Ui.Appearance.ApplicationTheme _currentTheme;
    public string AppVersion => $"Universal x86 Tuning Utility - {App.version}";

    public bool StartMinimised
    {
        get => StartupWindowState == WindowState.Minimized;
        set => StartupWindowState = value ? WindowState.Minimized : WindowState.Normal;
    }

    public bool StartMaximised
    {
        get => StartupWindowState == WindowState.Maximized;
        set => StartupWindowState = value ? WindowState.Maximized : WindowState.Normal;
    }

    public SettingsViewModel(ISettingsActionsService actions, IUserInteractionService interaction)
    {
        _actions = actions;
        _interaction = interaction;
    }

    protected override async Task InitializeAsync()
    {
        _loading = true;
        StartOnBoot = Settings.Default.StartOnBoot;
        StartupWindowState = Settings.Default.StartupWindowState;
        OpenGamesOnStartup = Settings.Default.OpenGamesOnStartup;
        MinimiseOnClose = Settings.Default.MinimizeClose;
        ApplyOnStart = Settings.Default.ApplyOnStart;
        AutoReapply = Settings.Default.AutoReapply;
        ReapplyInterval = Math.Clamp(Settings.Default.AutoReapplyTime, 1, 90);
        CheckUpdates = Settings.Default.UpdateCheck;
        StartAdaptive = Settings.Default.isStartAdpative;
        TrackGames = Settings.Default.isTrack;
        CurrentTheme = Wpf.Ui.Appearance.ApplicationThemeManager.GetAppTheme();
        _loading = false;
        await CheckForUpdatesAsync(false);
    }

    partial void OnStartOnBootChanged(bool value)
    {
        if (_loading) return;
        try { _actions.SetStartOnBoot(value); Save(); }
        catch (Exception error)
        {
            _loading = true;
            StartOnBoot = Settings.Default.StartOnBoot;
            _loading = false;
            _interaction.ShowError(error.Message);
        }
    }

    partial void OnStartupWindowStateChanged(WindowState value)
    {
        if (_loading) return;
        Settings.Default.StartupWindowState = value;
        Settings.Default.Save();
    }

    partial void OnOpenGamesOnStartupChanged(bool value) => Save();
    partial void OnMinimiseOnCloseChanged(bool value) => Save();
    partial void OnApplyOnStartChanged(bool value) => Save();
    partial void OnAutoReapplyChanged(bool value) => Save();
    partial void OnReapplyIntervalChanged(double value) => Save();
    partial void OnCheckUpdatesChanged(bool value) => Save();
    partial void OnStartAdaptiveChanged(bool value) => Save();
    partial void OnTrackGamesChanged(bool value) => Save();

    private void Save()
    {
        if (_loading) return;
        Settings.Default.StartOnBoot = StartOnBoot;
        Settings.Default.OpenGamesOnStartup = OpenGamesOnStartup;
        Settings.Default.MinimizeClose = MinimiseOnClose;
        Settings.Default.ApplyOnStart = ApplyOnStart;
        Settings.Default.AutoReapply = AutoReapply;
        Settings.Default.AutoReapplyTime = (int)Math.Clamp(ReapplyInterval, 1, 90);
        Settings.Default.UpdateCheck = CheckUpdates;
        Settings.Default.isStartAdpative = StartAdaptive;
        Settings.Default.isTrack = TrackGames;
        Settings.Default.Save();
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckUpdateAsync() => CheckForUpdatesAsync(true);

    private Task CheckForUpdatesAsync(bool userCheck) => RunCommandAsync(async () =>
    {
        int check = ++_updateCheck;
        DownloadVisibility = Visibility.Collapsed;
        UpdateMessage = "";
        try
        {
            var version = await _actions.CheckUpdateAsync();
            if (check != _updateCheck) return;
            if (version != null)
            {
                UpdateMessage = "An update for Universal x86 Tuning Utility has been found!";
                DownloadVisibility = Visibility.Visible;
            }
            else if (userCheck) UpdateMessage = "Universal x86 Tuning Utility is up to date!";
        }
        catch (Exception error)
        {
            if (userCheck && check == _updateCheck)
                UpdateMessage = error is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }
                    ? "No internet connection!" : "Unable to check for updates. Please try again later.";
            Serilog.Log.Error(error, "Failed to check for updates");
        }
    });

    [RelayCommand]
    private Task DownloadUpdateAsync() => RunCommandAsync(async () =>
    {
        ++_updateCheck;
        CanCheckForUpdates = false;
        UpdateMessage = "Universal x86 Tuning Utility will close and the installer will open when the download is complete";
        try
        {
            if (await _actions.DownloadUpdateAsync()) return;
            DownloadVisibility = Visibility.Collapsed;
            UpdateMessage = "Universal x86 Tuning Utility is up to date!";
        }
        catch (Exception error)
        {
            UpdateMessage = "The update could not be downloaded or started. Please try again.";
            Serilog.Log.Error(error, "Failed to download or start the update");
        }
        finally
        {
            CanCheckForUpdates = true;
        }
    });

    [RelayCommand]
    private void ChangeTheme(string parameter)
    {
        CurrentTheme = parameter == "theme_light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark;
        Wpf.Ui.Appearance.ApplicationThemeManager.Apply(CurrentTheme);
    }
}
