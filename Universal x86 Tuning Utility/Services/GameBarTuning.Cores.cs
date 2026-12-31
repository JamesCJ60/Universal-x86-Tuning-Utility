using System;
using System.Windows;
using Universal_x86_Tuning_Utility.ViewModels;

namespace Universal_x86_Tuning_Utility.Services;

internal static partial class GameBarTuning
{
    private static void CoreOffsets(Editor panel, CustomPresetsViewModel model)
    {
        if (model.AmdCCD1COVisibility == Visibility.Visible) AddCard(1);
        if (model.AmdCCD2COVisibility == Visibility.Visible) AddCard(2);

        void AddCard(int die)
        {
            panel.Group = $"AMD Per-Core Curve Optimiser (CCD{die})";
            for (int index = 1; index <= 12; index++)
            {
                var core = CoreOffset(model, die, index);
                panel.Limit($"CCD{die}Core{index}", $"Core {index} Offset", core.Enabled, core.Toggle,
                    core.Value, -50, 30, core.Update,
                    toolTip: $"Allows control to change the Curve Optimiser Frequency/Voltage curve offset for core {index}");
            }
        }
    }

    private static (bool Enabled, Action<bool> Toggle, double Value, Action<int> Update) CoreOffset(
        CustomPresetsViewModel m, int die, int core) => (die, core) switch
        {
            (1, 1) => (m.IsCCD1Core1Enabled, v => m.IsCCD1Core1Enabled = v, m.CCD1Core1, v => m.CCD1Core1 = v),
            (1, 2) => (m.IsCCD1Core2Enabled, v => m.IsCCD1Core2Enabled = v, m.CCD1Core2, v => m.CCD1Core2 = v),
            (1, 3) => (m.IsCCD1Core3Enabled, v => m.IsCCD1Core3Enabled = v, m.CCD1Core3, v => m.CCD1Core3 = v),
            (1, 4) => (m.IsCCD1Core4Enabled, v => m.IsCCD1Core4Enabled = v, m.CCD1Core4, v => m.CCD1Core4 = v),
            (1, 5) => (m.IsCCD1Core5Enabled, v => m.IsCCD1Core5Enabled = v, m.CCD1Core5, v => m.CCD1Core5 = v),
            (1, 6) => (m.IsCCD1Core6Enabled, v => m.IsCCD1Core6Enabled = v, m.CCD1Core6, v => m.CCD1Core6 = v),
            (1, 7) => (m.IsCCD1Core7Enabled, v => m.IsCCD1Core7Enabled = v, m.CCD1Core7, v => m.CCD1Core7 = v),
            (1, 8) => (m.IsCCD1Core8Enabled, v => m.IsCCD1Core8Enabled = v, m.CCD1Core8, v => m.CCD1Core8 = v),
            (1, 9) => (m.IsCCD1Core9Enabled, v => m.IsCCD1Core9Enabled = v, m.CCD1Core9, v => m.CCD1Core9 = v),
            (1, 10) => (m.IsCCD1Core10Enabled, v => m.IsCCD1Core10Enabled = v, m.CCD1Core10, v => m.CCD1Core10 = v),
            (1, 11) => (m.IsCCD1Core11Enabled, v => m.IsCCD1Core11Enabled = v, m.CCD1Core11, v => m.CCD1Core11 = v),
            (1, 12) => (m.IsCCD1Core12Enabled, v => m.IsCCD1Core12Enabled = v, m.CCD1Core12, v => m.CCD1Core12 = v),
            (2, 1) => (m.IsCCD2Core1Enabled, v => m.IsCCD2Core1Enabled = v, m.CCD2Core1, v => m.CCD2Core1 = v),
            (2, 2) => (m.IsCCD2Core2Enabled, v => m.IsCCD2Core2Enabled = v, m.CCD2Core2, v => m.CCD2Core2 = v),
            (2, 3) => (m.IsCCD2Core3Enabled, v => m.IsCCD2Core3Enabled = v, m.CCD2Core3, v => m.CCD2Core3 = v),
            (2, 4) => (m.IsCCD2Core4Enabled, v => m.IsCCD2Core4Enabled = v, m.CCD2Core4, v => m.CCD2Core4 = v),
            (2, 5) => (m.IsCCD2Core5Enabled, v => m.IsCCD2Core5Enabled = v, m.CCD2Core5, v => m.CCD2Core5 = v),
            (2, 6) => (m.IsCCD2Core6Enabled, v => m.IsCCD2Core6Enabled = v, m.CCD2Core6, v => m.CCD2Core6 = v),
            (2, 7) => (m.IsCCD2Core7Enabled, v => m.IsCCD2Core7Enabled = v, m.CCD2Core7, v => m.CCD2Core7 = v),
            (2, 8) => (m.IsCCD2Core8Enabled, v => m.IsCCD2Core8Enabled = v, m.CCD2Core8, v => m.CCD2Core8 = v),
            (2, 9) => (m.IsCCD2Core9Enabled, v => m.IsCCD2Core9Enabled = v, m.CCD2Core9, v => m.CCD2Core9 = v),
            (2, 10) => (m.IsCCD2Core10Enabled, v => m.IsCCD2Core10Enabled = v, m.CCD2Core10, v => m.CCD2Core10 = v),
            (2, 11) => (m.IsCCD2Core11Enabled, v => m.IsCCD2Core11Enabled = v, m.CCD2Core11, v => m.CCD2Core11 = v),
            (2, 12) => (m.IsCCD2Core12Enabled, v => m.IsCCD2Core12Enabled = v, m.CCD2Core12, v => m.CCD2Core12 = v),
            _ => throw new ArgumentOutOfRangeException(nameof(core))
        };
}
