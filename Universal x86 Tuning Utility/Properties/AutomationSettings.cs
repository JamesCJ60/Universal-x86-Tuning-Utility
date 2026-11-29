using System.Configuration;

namespace Universal_x86_Tuning_Utility.Properties;

internal sealed partial class Settings
{
    [UserScopedSetting]
    [DefaultSettingValue("")]
    public string LastAutomationPreset
    {
        get => (string)this[nameof(LastAutomationPreset)];
        set => this[nameof(LastAutomationPreset)] = value;
    }

    [UserScopedSetting]
    [DefaultSettingValue("")]
    public string LastAutomationArguments
    {
        get => (string)this[nameof(LastAutomationArguments)];
        set => this[nameof(LastAutomationArguments)] = value;
    }
}
