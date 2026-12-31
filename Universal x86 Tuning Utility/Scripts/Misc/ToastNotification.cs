using Microsoft.Toolkit.Uwp.Notifications;
using System;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility.Scripts.Misc
{
    internal class ToastNotification
    {
        public static void ShowToastNotification(string title = "", string body = "")
        {
            try
            {
                new ToastContentBuilder()
                    .AddText(LocalizationService.Get(title))
                    .AddText(LocalizationService.Get(body))
                    .Show();
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to show toast notification");
            }
        }
    }
}
