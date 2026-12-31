using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal readonly record struct PowerConditions(double Cpu, double Gpu, double Temperature, int Milliwatts)
{
    public double FrameRate { get; init; } = 0;
    internal bool CanTrack => Cpu is >= 0 and <= 100 && (Gpu is >= 0 and <= 100 || double.IsNaN(Gpu)) &&
        Temperature is > 0 and <= 115 && Milliwatts is >= 5000 and <= 300000 && FrameRate is >= 0 and <= 10000;
    internal bool IsValid => CanTrack && double.IsFinite(Gpu);
    internal bool HasSpareCapacity => Cpu is >= 0 and < 50 && Gpu is >= 0 and < 75;

    internal bool LoadIncreased(double previousCpu, double previousGpu)
    {
        bool wasLight = previousCpu < 50 && previousGpu < 75;
        return Cpu - previousCpu > 15 && Cpu >= (wasLight ? 50 : 75) ||
            Gpu - previousGpu > 15 && Gpu >= (wasLight ? 75 : 90);
    }

    internal bool Matches(PowerConditions other) => IsValid && other.IsValid &&
        (FrameRate == 0 || Math.Abs(FrameRate - other.FrameRate) <= Math.Max(.5, FrameRate * .02)) &&
        Math.Abs(Cpu - other.Cpu) <= 8 && Math.Abs(Gpu - other.Gpu) <= 8 &&
        Math.Abs(Temperature - other.Temperature) <= 8 &&
        Math.Abs(Milliwatts - other.Milliwatts) <= Math.Max(500, Milliwatts * .02);
}

internal sealed class AdaptivePowerMemory
{
    private sealed class Profile
    {
        public double Milliwatts { get; set; }
        public LearningState? Model { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }
    private sealed record Failure(string Key, PowerConditions Conditions, int Count, DateTimeOffset UpdatedAt)
    {
        internal TimeSpan Delay => TimeSpan.FromMinutes(2 << (Count - 1));
    }
    private sealed record Database(int Version, Dictionary<string, Profile> Profiles, List<Failure> Failures);

    private const int Capacity = 128;
    private const int MaxBytes = 256 * 1024;
    private readonly string path;
    private readonly Database data;
    private Profile? current;
    private string selected = "";
    private double average, duration, sampledAt = double.NaN;
    private int previousPower;
    private bool dirty;
    private long lastSave = Environment.TickCount64;

    internal AdaptivePowerMemory(string path)
    {
        this.path = path;
        data = Load(path);
    }

    internal static string Key(string executable, string context) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(executable.Trim().ToUpperInvariant() + "\n" + context)));

    internal static bool ValidKey(string? key) => key is { Length: 64 } && key.All(Uri.IsHexDigit);

    private static Database Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                if (stream.Length is > 0 and <= MaxBytes &&
                    JsonSerializer.Deserialize<Database>(stream) is { Version: 1, Profiles.Count: <= Capacity, Failures.Count: <= Capacity } saved &&
                    saved.Profiles.All(item => ValidKey(item.Key) && item.Value is { Milliwatts: >= 5000 and <= 300000 } &&
                        item.Value.Model is not { IsValid: false }) &&
                    saved.Failures.All(f => f != null && ValidKey(f.Key) && f.Conditions.IsValid && f.Count is >= 1 and <= 5))
                    return saved;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Debug(error, "Could not read adaptive power history");
        }
        return new Database(1, new(), new());
    }

    internal (double Power, LearningState? Model) Select(string key, int minimum, int maximum)
    {
        selected = key;
        average = duration = previousPower = 0;
        sampledAt = double.NaN;
        current = null;
        if (data.Profiles.TryGetValue(key, out var profile))
        {
            var age = DateTimeOffset.UtcNow - profile.UpdatedAt;
            if (age >= TimeSpan.Zero && age <= TimeSpan.FromDays(30))
            {
                current = profile;
                average = Math.Clamp(profile.Milliwatts, minimum, maximum);
                duration = 8;
                return (average, profile.Model);
            }
            dirty |= data.Profiles.Remove(key);
        }
        return ((minimum + maximum) / 2d, null);
    }

    internal void Observe(double now, int power, bool eligible, AdaptivePowerController controller)
    {
        if (selected.Length == 0) return;
        double elapsed = now - sampledAt;
        if (controller.LearningMemoryRejected && current?.Model != null)
        {
            current.Model = null;
            dirty = true;
        }
        if (eligible && previousPower > 0 && elapsed is > 0 and <= 1.5)
        {
            duration = Math.Min(120, duration + elapsed);
            average += (previousPower - average) * elapsed / duration;
            if (current == null)
            {
                if (data.Profiles.Count >= Capacity)
                    data.Profiles.Remove(data.Profiles.MinBy(pair => pair.Value.UpdatedAt).Key);
                data.Profiles[selected] = current = new Profile();
            }
            var model = controller.CaptureLearning();
            var timestamp = DateTimeOffset.UtcNow;
            if (Math.Abs(current.Milliwatts - average) >= 1 || current.Model != model ||
                timestamp - current.UpdatedAt >= TimeSpan.FromMinutes(10))
            {
                current.Milliwatts = average;
                current.Model = model is { IsValid: true } ? model : null;
                current.UpdatedAt = timestamp;
                dirty = true;
            }
        }
        sampledAt = now;
        previousPower = eligible ? power : 0;
    }

    internal bool AllowTrial(PowerConditions conditions)
    {
        if (data.Failures.Count == 0) return true;
        var now = DateTimeOffset.UtcNow;
        foreach (var failure in data.Failures)
            if (failure.Key == selected && failure.Conditions.Matches(conditions) &&
                now >= failure.UpdatedAt && now - failure.UpdatedAt < failure.Delay) return false;
        return true;
    }

    internal void FailedTrial(PowerConditions conditions)
    {
        if (selected.Length == 0 || !conditions.IsValid) return;
        var now = DateTimeOffset.UtcNow;
        var previous = data.Failures.Find(f => f.Key == selected && f.Conditions.Matches(conditions) &&
            now >= f.UpdatedAt && now - f.UpdatedAt <= TimeSpan.FromDays(7));
        if (previous != null) data.Failures.Remove(previous);
        if (data.Failures.Count == Capacity) data.Failures.RemoveAt(0);
        data.Failures.Add(new(selected, conditions, Math.Min(5, (previous?.Count ?? 0) + 1), now));
        dirty = true;
    }

    internal bool SaveDue => dirty && Environment.TickCount64 - lastSave >= 60000;

    internal void Flush()
    {
        if (!dirty) return;
        lastSave = Environment.TickCount64;
        dirty = !Save(path, data);
    }

    internal static bool Save<T>(string path, T data)
    {
        var temp = path + "." + Path.GetRandomFileName();
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            try
            {
                using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, data);
                File.Move(temp, path, true);
                return true;
            }
            finally { File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Debug(error, "Could not save adaptive history");
            return false;
        }
    }
}
