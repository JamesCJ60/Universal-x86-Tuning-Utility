using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal sealed class AdaptiveGpuLearning
{
    private sealed class Profile
    {
        public double ClockVariance { get; set; }
        public double FrameCovariance { get; set; }
        public double TargetClock { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private const int Capacity = 128;
    private readonly string path;
    private readonly Dictionary<string, Profile> profiles;
    private string selected = "";
    private Profile model = new();
    private long lastSave = Environment.TickCount64;
    private bool dirty;

    internal AdaptiveGpuLearning(string path)
    {
        this.path = path;
        profiles = Load(path);
    }

    private static Dictionary<string, Profile> Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                if (stream.Length is > 0 and <= 128 * 1024 &&
                    JsonSerializer.Deserialize<Dictionary<string, Profile>>(stream) is { Count: <= Capacity } saved &&
                    saved.All(p => AdaptivePowerMemory.ValidKey(p.Key) &&
                        p.Value is { ClockVariance: >= 0 and <= 4, FrameCovariance: >= 0 and <= 8, TargetClock: 0 or >= 200 and <= 3400 } &&
                        p.Value.FrameCovariance <= p.Value.ClockVariance * 2))
                    return saved;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Debug(error, "Could not read adaptive iGPU history");
        }
        return new();
    }

    internal void Select(string key)
    {
        selected = key;
        if (profiles.TryGetValue(key, out var saved))
        {
            var age = DateTimeOffset.UtcNow - saved.UpdatedAt;
            if (age >= TimeSpan.Zero && age <= TimeSpan.FromDays(30))
            {
                model = saved;
                return;
            }
            dirty |= profiles.Remove(key);
        }
        model = new();
    }

    internal void ObserveResponse(double clockChange, double fpsChange)
    {
        if (Math.Abs(clockChange) is < .015 or > .4 || fpsChange / clockChange is < 0 or > 2) return;
        model.ClockVariance = model.ClockVariance * .94 + clockChange * clockChange;
        model.FrameCovariance = model.FrameCovariance * .94 + clockChange * fpsChange;
        Remember();
    }

    internal void ObserveTarget(int clock)
    {
        if (model.TargetClock == 0) model.TargetClock = clock;
        else if (Math.Abs(model.TargetClock - clock) >= 1) model.TargetClock += (clock - model.TargetClock) * .15;
        else return;
        Remember();
    }

    internal int EstimateClock(int clock, double ratio)
    {
        double response = Math.Clamp((model.FrameCovariance + .008) / (model.ClockVariance + .01), .25, 1.5);
        double estimate = clock * (1 + (ratio - 1) / response);
        if (ratio > 1 && model.TargetClock > clock)
            estimate += Math.Clamp((model.TargetClock - estimate) * .3, -50, 50);
        return (int)Math.Round(estimate);
    }

    private void Remember()
    {
        if (selected.Length == 0) return;
        if (profiles.Count == Capacity && !profiles.ContainsKey(selected))
            profiles.Remove(profiles.MinBy(p => p.Value.UpdatedAt).Key);
        model.UpdatedAt = DateTimeOffset.UtcNow;
        profiles[selected] = model;
        dirty = true;
    }

    internal bool SaveDue => dirty && Environment.TickCount64 - lastSave >= 60000;

    internal void Save()
    {
        if (!dirty) return;
        lastSave = Environment.TickCount64;
        dirty = !AdaptivePowerMemory.Save(path, profiles);
    }
}
