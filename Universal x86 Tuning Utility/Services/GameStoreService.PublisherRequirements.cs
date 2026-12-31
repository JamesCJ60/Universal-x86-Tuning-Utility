using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static GameRequirements? PublisherRequirements(string store, string key, string html)
    {
        if (key.Length == 0 || store is not (Ea or Ubisoft or Rockstar)) return null;
        string? title = null;
        foreach (Match heading in Regex.Matches(html, @"<h([12])\b[^>]*>.*?</h[12]>", ShopOptions))
        {
            var text = ShopText(heading.Value);
            if (heading.Groups[1].Value == "1")
            {
                title ??= EditionKey(Regex.Replace(text, @"^Buy\s+", "", ShopOptions));
                continue;
            }
            if (!PublisherRequirementsHeading(store, key, title, EditionKey(text))) continue;
            var start = heading.Index + heading.Length;
            var section = html.Substring(start, Math.Min(65536, html.Length - start));
            var end = section.IndexOf("<h2", StringComparison.OrdinalIgnoreCase);
            var source = store switch
            {
                Ea => GameRequirementSource.Ea,
                Ubisoft => GameRequirementSource.Ubisoft,
                _ => GameRequirementSource.Rockstar
            };
            return PublisherSpecs(end < 0 ? section : section[..end], source);
        }
        return null;
    }

    private static bool PublisherRequirementsHeading(string store, string key, string? title, string heading)
    {
        if (store == Ubisoft)
            return heading == "SYSTEMREQUIREMENTSFOR" + key || heading == "SYSTEMREQUIREMENTSFOR" + key + "PCDIGITAL";
        if (store == Rockstar && title == "GRANDTHEFTAUTOVANDGRANDTHEFTAUTOONLINE")
            return key == "GRANDTHEFTAUTOVENHANCED" && heading == "GTAVENHANCEDSYSTEMREQUIREMENTS" ||
                   key == "GRANDTHEFTAUTOVLEGACY" && heading == "GTAVLEGACYSYSTEMREQUIREMENTS";
        return heading == "SYSTEMREQUIREMENTS" && (title == key ||
            store == Rockstar && title == "GRANDTHEFTAUTOIVTHECOMPLETEEDITION" && key == "GRANDTHEFTAUTOIVCOMPLETEEDITION");
    }

    private static GameRequirements? PublisherSpecs(string html, GameRequirementSource source)
    {
        var minimum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var recommended = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? fields = null;
        string? label = null;
        var windows = false;
        html = Regex.Replace(html, @"</?(?:sup|strong|em|b|i)\b[^>]*>", "", ShopOptions);
        foreach (var part in Regex.Split(html, "<[^>]+>", ShopOptions))
        {
            var value = WebUtility.HtmlDecode(part).Trim();
            if (value.Length == 0) continue;
            if (value.Length > 480)
            {
                label = null;
                continue;
            }
            var separator = value.IndexOf(':');
            var name = (separator > 0 ? value[..separator].TrimEnd() : value).ToUpperInvariant();
            if (fields != null && name is "MAC" or "MACOS" or "MAC OS" or "LINUX" or "ACCESSIBILITY") break;
            if (source == GameRequirementSource.Epic && name is "LOGIN ACCOUNTS REQUIRED" or "LANGUAGES SUPPORTED" or "ADDITIONAL NOTES") break;
            if (fields == null && name == "WINDOWS") windows = true;
            if (name is "MINIMUM" or "RECOMMENDED")
            {
                if (source == GameRequirementSource.Epic && !windows) break;
                if (fields == recommended || fields == minimum && name == "MINIMUM") break;
                fields = name == "MINIMUM" ? minimum : recommended;
                label = null;
                continue;
            }
            if (fields == null) continue;
            if (name.StartsWith("WINDOWS ", StringComparison.Ordinal)) name = name[8..];
            if (name.EndsWith(')')) name = Regex.Replace(name, @"\s*\((?:AMD|INTEL|NVIDIA)\)$", "", ShopOptions);
            var field = name switch
            {
                "OS" or "OS VERSION" or "OPERATING SYSTEM" or "SYSTEM" => "OS",
                "PROCESSOR" or "CPU" or "PROCESSOR (CPU)" or "CPU SPEED" => "Processor",
                "GRAPHICS" or "GRAPHICS CARD" or "VIDEO" or "VIDEO CARD" or "GPU" or "GRAPHICS (GPU)" or "VIDEO GRAPHICS" => "Graphics",
                "MEMORY" or "RAM" or "RAM MEMORY" or "SYSTEM MEMORY" or "MEMORY (RAM)" => "Memory",
                "DIRECTX" or "DIRECTX VERSION" => "DirectX",
                "VRAM" => "VRAM",
                "OTHER" => "Other",
                _ => null
            };
            if (field != null)
            {
                label = field;
                if (separator < 0 || separator == value.Length - 1) continue;
                value = value[(separator + 1)..].TrimStart();
            }
            if (label == null) continue;
            if (source == GameRequirementSource.Rockstar && value.StartsWith(label + " ", StringComparison.OrdinalIgnoreCase))
                value = value[(label.Length + 1)..].TrimStart();
            if (!fields.TryAdd(label, value) && label is "Processor" or "Graphics" &&
                fields[label] != value && fields[label].Length + value.Length + 3 <= 480)
                fields[label] += " / " + value;
            label = null;
        }
        if (windows)
        {
            minimum.TryAdd("OS", "Windows");
            recommended.TryAdd("OS", "Windows");
        }
        return StoreSpecs(WindowsSpec(minimum, true), WindowsSpec(recommended, true), source);
    }
}
