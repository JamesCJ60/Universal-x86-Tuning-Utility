using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32.TaskScheduler;
using Universal_x86_Tuning_Utility.Properties;
using Task = System.Threading.Tasks.Task;

namespace Universal_x86_Tuning_Utility.Services;

public interface ISettingsActionsService
{
    void SetStartOnBoot(bool enabled);
    Task<string?> CheckUpdateAsync();
    Task<bool> DownloadUpdateAsync();
}

public sealed class SettingsActionsService : ISettingsActionsService
{
    private readonly ApplicationExitService _exit;

    public SettingsActionsService(ApplicationExitService exit) => _exit = exit;

    private static UpdateManager CreateUpdater() => new("JamesCJ60", "Universal-x86-Tuning-Utility", App.version,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UXTU", "Updates"), Settings.Default.IncludePreReleases);

    public void SetStartOnBoot(bool enabled)
    {
        using var scheduler = new TaskService();
        if (scheduler.RootFolder.AllTasks.Any(t => t.Name == "UXTU")) scheduler.RootFolder.DeleteTask("UXTU");
        if (!enabled) return;
        var definition = scheduler.NewTask();
        definition.Principal.RunLevel = TaskRunLevel.Highest;
        definition.RegistrationInfo.Description = "Start UXTU";
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.DisallowStartOnRemoteAppSession = false;
        definition.Triggers.Add(new LogonTrigger());
        definition.Actions.Add(Path.Combine(AppContext.BaseDirectory, typeof(App).Assembly.GetName().Name + ".exe"));
        scheduler.RootFolder.RegisterTaskDefinition("UXTU", definition);
    }

    public async Task<string?> CheckUpdateAsync()
    {
        var updater = CreateUpdater();
        return await updater.IsUpdateAvailable() ? updater.NewVersion : null;
    }

    public async Task<bool> DownloadUpdateAsync()
    {
        var updater = CreateUpdater();
        if (!await updater.DownloadAndInstallUpdate()) return false;
        _exit.RequestExit(() => { });
        return true;
    }
}
