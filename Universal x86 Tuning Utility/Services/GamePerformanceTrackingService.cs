using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Services.Performance;
using static Universal_x86_Tuning_Utility.Scripts.Game_Manager;

namespace Universal_x86_Tuning_Utility.Services
{
    internal sealed class GamePerformanceTrackingService : BackgroundService
    {
        private const int SampleLimit = 120;
        private readonly IFpsMonitoringService _fps;
        private readonly IHardwareMonitoringService _hardware;
        private readonly List<(Process Process, GameLauncherItem Game)> _running = new();
        private IDisposable? _sensors;
        private GameSession? _session;
        private long _retrySensorsAfter;
        internal static event Action<string, GameData>? StatisticsUpdated;

        public GamePerformanceTrackingService(IFpsMonitoringService fps, IHardwareMonitoringService hardware)
        {
            _fps = fps;
            _hardware = hardware;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!Settings.Default.isTrack)
                    await WaitForTrackingAsync(stoppingToken).ConfigureAwait(false);
                await TrackAsync(stoppingToken).ConfigureAwait(false);
            }
        }

        private static async Task WaitForTrackingAsync(CancellationToken token)
        {
            var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void SettingsChanged(object? sender, PropertyChangedEventArgs args)
            {
                if ((args.PropertyName is null or "" or nameof(Settings.isTrack)) && Settings.Default.isTrack)
                    enabled.TrySetResult();
            }

            Settings.Default.PropertyChanged += SettingsChanged;
            try
            {
                if (!Settings.Default.isTrack) await enabled.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally { Settings.Default.PropertyChanged -= SettingsChanged; }
        }

        private async Task TrackAsync(CancellationToken stoppingToken)
        {
            IDisposable? lease = null;
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    if (!Settings.Default.isTrack) break;

                    lease ??= _fps.Acquire();
                    FpsMetricsSnapshot snapshot = _fps.Latest;
                    var game = UpdateRunningGames(snapshot);
                    var active = _running.Count == 0 ? null : _running[^1].Game;
                    await SwitchPresetAsync(active).ConfigureAwait(false);
                    if (_session != null && _session.Name != active?.gameName)
                    {
                        _session.Save();
                        _session = null;
                    }
                    if (active == null)
                    {
                        ReleaseSensors();
                        continue;
                    }
                    if (game == null || !Settings.Default.isTrack || stoppingToken.IsCancellationRequested) continue;
                    try
                    {
                        _session ??= new GameSession(game.gameName);
                        _session.Record(snapshot, ReadHardware());
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
                    {
                        Serilog.Log.Warning(error, "Could not update game statistics");
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                lease?.Dispose();
                await StopTrackingAsync().ConfigureAwait(false);
            }
        }

        private static async Task SwitchPresetAsync(GameLauncherItem? game)
        {
            try { await GamePresetService.UpdateAsync(game).ConfigureAwait(false); }
            catch (Exception error) { Serilog.Log.Warning(error, "Could not switch the game preset"); }
        }

        private async Task StopTrackingAsync()
        {
            foreach (var item in _running) item.Process.Dispose();
            _running.Clear();
            _session?.Save();
            _session = null;
            ReleaseSensors();
            await SwitchPresetAsync(null).ConfigureAwait(false);
        }

        private GameLauncherItem? UpdateRunningGames(FpsMetricsSnapshot snapshot)
        {
            for (var i = _running.Count - 1; i >= 0; i--)
            {
                var process = _running[i].Process;
                try { if (!process.HasExited) continue; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
                _running.RemoveAt(i);
                process.Dispose();
            }
            if (!snapshot.IsAvailable || snapshot.Fps <= 0 || snapshot.ProcessId <= 0) return null;
            for (var i = _running.Count - 1; i >= 0; i--)
            {
                var item = _running[i];
                if (item.Process.Id != snapshot.ProcessId) continue;
                if (i != _running.Count - 1)
                {
                    _running.RemoveAt(i);
                    _running.Add(item);
                }
                return item.Game;
            }
            var game = FindGame(snapshot);
            if (game == null) return null;
            try
            {
                var process = Process.GetProcessById(snapshot.ProcessId);
                _running.Add((process, game));
                return game;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
        }

        private HardwareMetricsSnapshot? ReadHardware()
        {
            if (Environment.TickCount64 < _retrySensorsAfter) return null;
            try
            {
                _sensors ??= _hardware.Acquire(HardwareMonitoringCategory.Cpu | HardwareMonitoringCategory.Gpu);
                return _hardware.ReadSnapshot();
            }
            catch (Exception error)
            {
                Serilog.Log.Debug(error, "Game hardware readings unavailable");
                _retrySensorsAfter = Environment.TickCount64 + 30000;
                ReleaseSensors();
                return null;
            }
        }

        private void ReleaseSensors()
        {
            try { _sensors?.Dispose(); }
            catch (Exception error) { Serilog.Log.Debug(error, "Could not release game sensors"); }
            _sensors = null;
        }

        private static GameLauncherItem? FindGame(FpsMetricsSnapshot snapshot)
        {
            var games = Game_Manager.installedGames;
            var executableName = Path.GetFileNameWithoutExtension(snapshot.ExecutablePath.AsSpan());
            for (int i = 0; i < games.Count; i++)
            {
                var game = games[i];
                if (!string.IsNullOrWhiteSpace(game.exe))
                {
                    if (Path.IsPathFullyQualified(game.exe))
                    {
                        if (string.Equals(game.exe, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                            return game;
                        continue;
                    }
                    var name = game.exe.AsSpan();
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                    if (executableName.Equals(name, StringComparison.OrdinalIgnoreCase)) return game;
                }
                if (!string.IsNullOrEmpty(game.path) && Path.IsPathFullyQualified(game.path) &&
                    snapshot.ExecutablePath.StartsWith(game.path, StringComparison.OrdinalIgnoreCase) &&
                    (Path.EndsInDirectorySeparator(game.path) || snapshot.ExecutablePath.Length > game.path.Length && snapshot.ExecutablePath[game.path.Length] == Path.DirectorySeparatorChar))
                    return game;
                if (!string.IsNullOrWhiteSpace(game.gameName) && string.Equals(snapshot.ProcessName, game.gameName, StringComparison.OrdinalIgnoreCase))
                    return game;
            }

            return null;
        }

        private sealed class GameSession
        {
            private readonly GameDataManager _manager = new(Path.Combine(Settings.Default.Path, "gameData.json"));
            private readonly GameData _data;
            private readonly Queue<double> _fps;
            private readonly Queue<double> _times;
            private int _pending;
            internal string Name { get; }

            internal GameSession(string name)
            {
                Name = name;
                _data = _manager.GetPreset(name) ?? new GameData();
                _fps = ReadSamples(_data.fpsAvData);
                _times = ReadSamples(_data.msAvData);
            }

            private static Queue<double> ReadSamples(string? serialised)
            {
                var values = new Queue<double>(SampleLimit);
                foreach (var text in (serialised ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).TakeLast(SampleLimit))
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                        values.Enqueue(value);
                return values;
            }

            internal void Record(FpsMetricsSnapshot snapshot, HardwareMetricsSnapshot? hardware)
            {
                if (_fps.Count == SampleLimit) _fps.Dequeue();
                if (_times.Count == SampleLimit) _times.Dequeue();
                _fps.Enqueue(snapshot.Fps);
                _times.Enqueue(snapshot.FrameTimeMs);
                _data.PlayedSeconds++;
                if (hardware != null) _data.Hardware = _data.Hardware.Add(hardware);
                _data.fpsData = _fps.Average().ToString("0", CultureInfo.InvariantCulture);
                _data.msData = _times.Average().ToString("0.##", CultureInfo.InvariantCulture);
                if (++_pending >= 15) Save();
                StatisticsUpdated?.Invoke(Name, _data);
            }

            internal void Save()
            {
                if (_pending == 0) return;
                try
                {
                    _data.fpsAvData = string.Join(",", _fps.Select(v => v.ToString("0", CultureInfo.InvariantCulture)));
                    _data.msAvData = string.Join(",", _times.Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)));
                    _manager.SavePreset(Name, _data);
                    _pending = 0;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
                {
                    _pending = 1;
                    Serilog.Log.Warning(error, "Could not save game statistics");
                }
            }
        }
    }
}
