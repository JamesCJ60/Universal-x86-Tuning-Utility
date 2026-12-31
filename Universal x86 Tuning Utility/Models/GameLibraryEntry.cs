using CommunityToolkit.Mvvm.ComponentModel;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility.Models;

public partial class GameLibraryEntry : ObservableObject
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Launcher { get; init; } = "";
    public string Path { get; init; } = "";
    public string Executable { get; init; } = "";
    public string LaunchCommand { get; init; } = "";
    public string IconPath { get; init; } = "";
    public bool IsManual => Launcher == "Manually added game";
    internal GameHardwareAverages Hardware { get; set; }
    [ObservableProperty] private string _framesPerSecond = "–";
    [ObservableProperty] private string _frameTime = "–";
    [ObservableProperty] private long _playedSeconds;
}
