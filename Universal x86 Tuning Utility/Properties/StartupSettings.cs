using System;
using System.Configuration;
using System.Windows;
using System.Windows.Forms;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Properties;

internal sealed partial class Settings
{
    [UserScopedSetting]
    [DefaultSettingValue("")]
    public bool? StartMaximised
    {
        get => (bool?)this[nameof(StartMaximised)];
        set => this[nameof(StartMaximised)] = value;
    }

    [UserScopedSetting]
    [DefaultSettingValue("False")]
    public bool OpenGamesOnStartup
    {
        get => (bool)this[nameof(OpenGamesOnStartup)];
        set => this[nameof(OpenGamesOnStartup)] = value;
    }

    internal WindowState StartupWindowState
    {
        get
        {
            if (StartMini) return WindowState.Minimized;
            bool maximise = StartMaximised ?? (Screen.AllScreens.Length == 1 &&
                ShouldMaximiseOnStartup(GetSystemInfo.Manufacturer, App.product, SystemInformation.PowerStatus.BatteryChargeStatus));
            return maximise ? WindowState.Maximized : WindowState.Normal;
        }
        set
        {
            StartMini = value == WindowState.Minimized;
            StartMaximised = value == WindowState.Maximized;
        }
    }

    private static bool ShouldMaximiseOnStartup(string manufacturer, string product, BatteryChargeStatus batteryStatus)
    {
        if (manufacturer.Contains("AYANEO", StringComparison.OrdinalIgnoreCase))
            return batteryStatus != BatteryChargeStatus.Unknown && (batteryStatus & BatteryChargeStatus.NoSystemBattery) == 0;

        return manufacturer.Contains("GPD", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("ONEXPLAYER", StringComparison.OrdinalIgnoreCase);
    }
}
