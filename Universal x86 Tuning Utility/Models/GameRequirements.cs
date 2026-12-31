using System;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Universal_x86_Tuning_Utility.Models;

public sealed record GameSystemSpec(string? Cpu, string? Gpu, string? Ram);

[Flags]
public enum GameRequirementSource
{
    Steam = 1, Gog = 2, Epic = 4, Rockstar = 8, Ea = 16, Ubisoft = 32, Microsoft = 64, BattleNet = 128
}

public sealed record GameRequirements(GameSystemSpec Minimum, GameSystemSpec Recommended)
{
    public GameRequirementSource Sources { get; init; } = GameRequirementSource.Steam;

    internal bool IsComplete => Minimum is { Cpu: not null, Gpu: not null, Ram: not null } &&
        Recommended is { Cpu: not null, Gpu: not null, Ram: not null };

    internal GameRequirements Supplement(GameRequirements? other)
    {
        if (other?.Minimum == null || other.Recommended == null || IsComplete) return this;
        static GameSystemSpec Fill(GameSystemSpec current, GameSystemSpec extra) =>
            new(current.Cpu ?? extra.Cpu, current.Gpu ?? extra.Gpu, current.Ram ?? extra.Ram);

        var minimum = Fill(Minimum, other.Minimum);
        var recommended = Fill(Recommended, other.Recommended);
        if (minimum == Minimum && recommended == Recommended) return this;
        return new(minimum, recommended) { Sources = Sources | other.Sources };
    }

    internal static GameRequirements? FromSteam(JsonElement requirements)
    {
        if (requirements.ValueKind != JsonValueKind.Object) return null;
        GameSystemSpec Read(string key) => requirements.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? Parse(field.GetString()) : Empty;
        var minimum = Read("minimum");
        var recommended = Read("recommended");
        return minimum == Empty && recommended == Empty ? null : new(minimum, recommended);
    }

    private static readonly GameSystemSpec Empty = new(null, null, null);

    internal bool MemoryOnly => Minimum.Cpu == null && Minimum.Gpu == null && Recommended.Cpu == null &&
        Recommended.Gpu == null && (Minimum.Ram != null || Recommended.Ram != null);

    internal static string? DirectXRequirement(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var version = Regex.Replace(value, @"^(?:directx\s*|version\s+)+", "", RegexOptions.IgnoreCase);
        return Regex.IsMatch(version, @"^\d{1,2}(?:\.\d)?[a-c]?\b", RegexOptions.IgnoreCase) ? "DirectX " + version : null;
    }

    private static GameSystemSpec Parse(string? html)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length > 32768) return Empty;
        var lines = Regex.Replace(html, @"</(?:t[dh]|dt)>\s*<(?:t[dh]|dd)\b[^>]*>", ": ", RegexOptions.IgnoreCase);
        lines = Regex.Replace(lines, @"</?br\b[^>]*>[ \t]*(?:\r?\n)?", "\r", RegexOptions.IgnoreCase);
        lines = Regex.Replace(lines, @"</?(?:li|p|div|ul|tr|dt|dd)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        lines = Regex.Replace(lines, @"<(?:b|strong)\b[^>]*>\s*(CPU(?: speed)?|processor(?: speed| \(CPU\)|\(s\))?|GPU|graphics(?: card| \(GPU\)| adapter| processor)?|" +
            @"video card(?:\(s\))?|video graphics|RAM|system RAM|memory(?: \(RAM\))?|system memory|DirectX®?|storage|OS)\s*[:：]?\s*</(?:b|strong)>[ \t]*[:：]?",
            "\n$1: ", RegexOptions.IgnoreCase);
        lines = WebUtility.HtmlDecode(Regex.Replace(lines, @"<[^>]{1,512}>", " "));
        lines = Regex.Replace(lines, @"(?<=[:：])[^\S\r\n]*\r(?=[^:：\r\n]+(?:[\r\n]|$))", " ");
        string? cpu = null, gpu = null, ram = null, directX = null;
        foreach (var line in lines.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOfAny(new[] { ':', '：' });
            if (separator is < 1 or > 48) continue;
            var value = Regex.Replace(line[(separator + 1)..], @"\s+", " ").Trim(' ', ':');
            if (value.Length is 0 or > 480 || value is "-" or "–" or "N/A" or "TBD") continue;
            switch (line[..separator].Trim().Replace('İ', 'I').ToLowerInvariant())
            {
                case "cpu speed": case "processor speed": case "processor (cpu)": case "processor(s)":
                case "cpu": case "processor": case "procesador": case "processeur": case "prozessor":
                case "processore": case "processador": case "procesor": case "процессор": case "процесор":
                case "işlemci": case "프로세서": case "プロセッサー": case "处理器": case "處理器":
                case "ตัวประมวลผล": case "المعالج": case "prosesor":
                    cpu ??= value;
                    break;
                case "directx": case "directx®":
                    directX = DirectXRequirement(value);
                    break;
                case "graphics (gpu)": case "video card(s)": case "video graphics": case "graphics adapter":
                case "gpu": case "graphics": case "graphics card": case "video card": case "graphics processor": case "video": case "그래픽":
                case "grafik": case "grafikkarte": case "gráficos": case "placa de vídeo": case "placa gráfica":
                case "carte graphique": case "graphismes": case "graphiques": case "scheda video": case "scheda grafica":
                case "grafische kaart": case "karta graficzna": case "видеокарта": case "відеокарта":
                case "ekran kartı": case "グラフィック": case "显卡": case "顯示卡": case "กราฟิก":
                case "الرسوميات": case "grafis":
                    gpu ??= value;
                    break;
                case "system memory": case "memory (ram)": case "system ram":
                case "ram": case "memory": case "arbeitsspeicher": case "mémoire vive": case "mémoire": case "메모리":
                case "memoria": case "memória": case "geheugen": case "pamięć": case "оперативная память":
                case "оперативна пам’ять": case "оперативна пам'ять": case "bellek": case "メモリー":
                case "メモリ": case "内存": case "記憶體": case "หน่วยความจำ": case "الذاكرة": case "memori":
                    ram ??= value;
                    break;
            }
        }
        return new(cpu, gpu ?? directX, ram);
    }
}
