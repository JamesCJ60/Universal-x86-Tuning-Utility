using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Services;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.ViewModels;

public partial class SettingsViewModel
{
    [ObservableProperty] private string _widgetStatus = Get("Loading…");
    [ObservableProperty] private string? _widgetUpdateStatus;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(WidgetInstallLabel))]
    private bool _widgetUpdateAvailable;
    public string WidgetInstallLabel => WidgetUpdateAvailable ? "Update" : "Install";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(InstallWidgetCommand))]
    private bool _canInstallWidget;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(UninstallWidgetCommand))]
    private bool _canUninstallWidget;
    private bool _updatingWidget;
    private int _widgetCheck;

    internal async Task CheckWidgetAsync()
    {
        if (_updatingWidget) return;
        int check = ++_widgetCheck;
        CanInstallWidget = CanUninstallWidget = false;
        try
        {
            var (installed, bundled, cleanup) = await GameBarPackage.StatusAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (_updatingWidget || check != _widgetCheck) return;
            SetWidgetStatus(installed, bundled, cleanup);
        }
        catch (Exception error)
        {
            if (_updatingWidget || check != _widgetCheck) return;
            SetWidgetStatus(null, null, false);
            Serilog.Log.Debug(error, "Unable to check the Game Bar widget");
        }
    }

    private void SetWidgetStatus(Version? installed, Version? bundled, bool cleanup)
    {
        WidgetUpdateAvailable = installed != null && bundled > installed;
        CanInstallWidget = bundled != null && (installed == null || WidgetUpdateAvailable);
        CanUninstallWidget = installed != null || cleanup;
        int fields = WidgetUpdateAvailable && installed?.ToString(3) == bundled?.ToString(3) ? 4 : 3;
        WidgetStatus = installed != null ? Get("Installed") + " " + installed.ToString(fields)
            : cleanup ? Get("Select Uninstall to finish removing the widget certificate.")
            : CanInstallWidget ? Get("Not installed") : Get("This setting is unavailable.");
        WidgetUpdateStatus = WidgetUpdateAvailable ? Format("Available {0}", bundled!.ToString(fields)) : null;
    }

    [RelayCommand(CanExecute = nameof(CanInstallWidget))]
    private Task InstallWidgetAsync() => ChangeWidgetAsync(true);

    [RelayCommand(CanExecute = nameof(CanUninstallWidget))]
    private Task UninstallWidgetAsync() => ChangeWidgetAsync(false);

    private async Task ChangeWidgetAsync(bool install)
    {
        if (_updatingWidget || !(install ? CanInstallWidget : CanUninstallWidget)) return;
        _updatingWidget = true;
        ++_widgetCheck;
        CanInstallWidget = CanUninstallWidget = false;
        WidgetUpdateStatus = null;
        WidgetStatus = Get(!install ? "Uninstalling…" : WidgetUpdateAvailable ? "Updating…" : "Installing…");
        string? failure = null;
        try
        {
            await GameBarPackage.ChangeAsync(install);
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Game Bar widget deployment failed");
            failure = error.Message;
        }
        finally
        {
            _updatingWidget = false;
            await CheckWidgetAsync();
        }
        if (failure != null) _interaction.ShowError(failure);
    }
}
