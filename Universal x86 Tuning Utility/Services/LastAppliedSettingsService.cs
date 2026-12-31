using System;
using System.Windows;

namespace Universal_x86_Tuning_Utility.Services
{
    public sealed record LastAppliedSettings(string Arguments, string? PresetName, bool LocalizePresetName, bool FromAutomation = false);

    public static class LastAppliedSettingsService
    {
        private static readonly object Sync = new();
        private static LastAppliedSettings? current;
        private static volatile LastAppliedSettings? global;
        private static volatile string? activePremade;
        internal static LastAppliedSettings? Global => global;
        internal static string? ActivePremade => activePremade;
        internal static event Action? PremadeChanged;

        public static event EventHandler? Changed;

        public static LastAppliedSettings? Current
        {
            get
            {
                lock (Sync)
                {
                    return current;
                }
            }
        }

        internal static void ClearPremade()
        {
            lock (Sync)
            {
                if (activePremade == null) return;
                activePremade = null;
            }
            PremadeChanged?.Invoke();
        }

        public static void Update(string arguments, string? presetName, bool localizePresetName, bool fromAutomation = false,
            bool isGlobal = false, bool reapply = false, bool restored = false)
        {
            bool notify;
            bool selectionChanged;
            lock (Sync)
            {
                bool preserve = reapply && current?.Arguments == arguments;
                if (preserve && string.IsNullOrWhiteSpace(presetName))
                {
                    presetName = current?.PresetName;
                    localizePresetName = current?.LocalizePresetName ?? false;
                    fromAutomation = current?.FromAutomation ?? false;
                }

                var next = restored || preserve ? activePremade : localizePresetName ? presetName : null;
                selectionChanged = next != activePremade;
                activePremade = next;
                var value = new LastAppliedSettings(arguments, presetName, localizePresetName, fromAutomation);
                if (isGlobal) global = value;
                notify = fromAutomation || value != current;
                current = value;
            }

            if (selectionChanged) PremadeChanged?.Invoke();
            if (!notify) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(RaiseChanged));
                return;
            }

            RaiseChanged();
        }

        private static void RaiseChanged() => Changed?.Invoke(null, EventArgs.Empty);
    }
}
