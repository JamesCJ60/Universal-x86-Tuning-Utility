using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Services;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.Models;

public enum GamePerformanceRating { Unknown, Poorly, OK, Well }

public sealed record GameRequirementRow(string Label, string Device, string Minimum, string Recommended, GamePerformanceRating Rating);

public sealed record GameCompatibility(GamePerformanceRating Rating, string Summary, IReadOnlyList<GameRequirementRow> Rows)
{
    public string? ActivePowerLimits { get; init; }
    public string? PresetPowerLimits { get; init; }

    public string Verdict => Get(Rating switch
    {
        GamePerformanceRating.Well => "Good",
        GamePerformanceRating.OK => "OK",
        GamePerformanceRating.Poorly => "Poor",
        _ => "?"
    });

    internal GameRequirementSource Sources { get; init; } = GameRequirementSource.Steam;

    public string Source
    {
        get
        {
            var stores = new List<string>(8);
            if (Sources.HasFlag(GameRequirementSource.Steam)) stores.Add("Steam");
            if (Sources.HasFlag(GameRequirementSource.Gog)) stores.Add("GOG");
            if (Sources.HasFlag(GameRequirementSource.Epic)) stores.Add("Epic Games");
            if (Sources.HasFlag(GameRequirementSource.Rockstar)) stores.Add("Rockstar Games");
            if (Sources.HasFlag(GameRequirementSource.Ea)) stores.Add("EA");
            if (Sources.HasFlag(GameRequirementSource.Ubisoft)) stores.Add("Ubisoft");
            if (Sources.HasFlag(GameRequirementSource.Microsoft)) stores.Add("Microsoft Store");
            if (Sources.HasFlag(GameRequirementSource.BattleNet)) stores.Add("Battle.net");
            return Format("Estimated from {0} requirements and hardware comparisons by TechPowerUp, Tom’s Hardware and Notebookcheck.",
                string.Join(" / ", stores));
        }
    }

    internal static Task<GameCompatibility?> EvaluateAsync(GameRequirements? requirements, CancellationToken token)
    {
        if (requirements?.Minimum == null || requirements.Recommended == null) return Task.FromResult<GameCompatibility?>(null);
        return Task.Run(() =>
        {
            try
            {
                var checkGraphicsLevel = GameGpuPerformance.RequiresFeatureLevel(requirements.Minimum.Gpu) ||
                    GameGpuPerformance.RequiresFeatureLevel(requirements.Recommended.Gpu);
                var checkDirect3D12 = GameGpuPerformance.RequiresDirect3D12(requirements.Minimum.Gpu) ||
                    GameGpuPerformance.RequiresDirect3D12(requirements.Recommended.Gpu);
                return Evaluate(requirements, GameDeviceSpecs.Read(checkGraphicsLevel, checkDirect3D12));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Serilog.Log.Debug(error, "Game performance estimate unavailable");
                return null;
            }
        }, token);
    }

    internal static GameCompatibility? Evaluate(GameRequirements requirements, GameDeviceSpecs device)
    {
        var min = requirements.Minimum;
        var rec = requirements.Recommended;
        var rows = new List<GameRequirementRow>(3);
        static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "–" : value;
        void Add(string name, string available, string? low, string? high, Func<GameSystemSpec, bool?> meets)
        {
            if (string.IsNullOrWhiteSpace(low) && string.IsNullOrWhiteSpace(high)) return;
            var minimum = string.IsNullOrWhiteSpace(low) ? null : meets(min);
            var recommended = string.IsNullOrWhiteSpace(high) ? null : meets(rec);
            var rating = minimum == false ? GamePerformanceRating.Poorly
                : recommended == true ? GamePerformanceRating.Well
                : minimum == true ? GamePerformanceRating.OK : GamePerformanceRating.Unknown;
            rows.Add(new(name, Display(available), Display(low), Display(high), rating));
        }

        Add("CPU", device.Cpu, min.Cpu, rec.Cpu, spec => GameCpuPerformance.Compare(device.Cpu, spec.Cpu));
        string graphics = device.IsIntegrated == false && device.VramGb is > 0 ? $"{device.Gpu} ({device.VramGb:0.#}\u00A0GB)" : device.Gpu;
        Add("GPU", graphics, min.Gpu, rec.Gpu, spec => GameGpuPerformance.Compare(device, spec));
        Add("RAM", device.RamGb is > 0 ? $"{device.RamGb:0.#} GB" : "", min.Ram, rec.Ram,
            spec => device.RamGb is double gb && GameMemory.Gigabytes(spec.Ram) is double needed ? gb >= needed : null);

        if (rows.Count == 0) return null;
        var failed = rows.Where(row => row.Rating == GamePerformanceRating.Poorly).Select(row => row.Label).ToArray();
        GameCompatibility Result(GamePerformanceRating rating, string summary) =>
            new(rating, summary, rows) { Sources = requirements.Sources };
        if (failed.Length != 0)
            return Result(GamePerformanceRating.Poorly, Format("Below minimum requirements ({0})", string.Join(", ", failed)));

        if (requirements.MemoryOnly)
            return Result(GamePerformanceRating.Unknown, Get("RAM requirements alone are not enough to estimate performance."));

        if (rows.Count < 2 || !rows.Any(r => r.Label == "CPU") || rows.Any(r => r.Rating == GamePerformanceRating.Unknown))
            return Result(GamePerformanceRating.Unknown, Get("Some hardware could not be compared."));

        bool recommended = rows.All(row => row.Rating == GamePerformanceRating.Well);
        var summary = recommended ? Get("Meets the recommended requirements.") : Get("Meets the minimum requirements.");
        if (!rows.Any(row => row.Label == "GPU")) summary += " " + Get("No graphics requirements were listed.");
        return Result(recommended ? GamePerformanceRating.Well : GamePerformanceRating.OK, summary);
    }
}
