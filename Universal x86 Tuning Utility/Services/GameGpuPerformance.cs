using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Universal_x86_Tuning_Utility.Models;
using Vortice.Direct3D;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameGpuPerformance
{
    internal const string TechPowerUp7600Xt = "https://www.techpowerup.com/318725/price-cuts-bring-the-geforce-rtx-4060-ti-to-within-usd-15-of-radeon-rx-7600-xt";
    internal const string TechPowerUp7700Xt = "https://www.techpowerup.com/316897/amd-radeon-rx-7700-xt-now-as-low-as-usd-399";
    internal const string TechPowerUp7900Xtx = "https://www.techpowerup.com/311160/amd-radeon-rx-7900-xtx-drops-to-usd-799-pressure-on-rtx-4070-ti";
    internal const string DesktopReference = "https://www.tomshardware.com/reviews/gpu-hierarchy,4388.html";
    internal const string MobileReference = "https://www.notebookcheck.net/Mobile-Graphics-Cards-Benchmark-List.844.0.html";

    private static readonly Regex Models = new(
        @"\b(?:(?:RTX|GTX|GT|RX|R[579]|GTS)\s*-?\s*\d{3,4}(?:\s*(?:TI\s*SUPER|TI|SUPER|XTX|XT|GRE|M\s*XT|X|M|S))?" +
        @"|(?:(?:NVIDIA|GEFORCE)\s*(?:[6-9]\s+SERIES\s+)?(?<geforce>6800|7600|8600|8800|9600|9800)(?:\s*(?:GTX|GTS|GT|GS|ULTRA))?" +
        @"|GEFORCE\s*(?<geforce>3)(?!\d|\s*SERIES\b|[.,]\d)(?:\s*TI\s*[25]00)?" +
        @"|(?:ATI|AMD|RADEON)\s*(?<ati>X850|X16[05]0|X?1800|X1950|38[057]0|48[0579]0|5[78][57]0|6770|6850|77[579]0|7[89][57]0)(?:\s*(?:XT|PRO))?" +
        @"|(?:AMD|RADEON)\s*(?<r9>(?:2[789]|3[89])0X?)" +
        @"|(?:AMD|RADEON)\s*(?<rx>[45][78]0|[5679]\d{3}\s*(?:XTX|XT|GRE))" +
        @"|(?:NVIDIA|GEFORCE)\s*(?<gtx>10[5678]0)(?:\s*(?<suffix>TI))?)(?!\s*[MG](?:I?B|HZ)\b)" +
        @"|(?<number>\d{3,4})\s*(?<prefix>GTX|RTX)(?:\s*(?<suffix>TI|SUPER))?(?!\s*\d{3,4})" +
        @"|(?:RADEON\s*)?(?:HD\s*\d{4}|VEGA\s*\d{1,2}|[6789]\d{2,3}[MS])" +
        @"|(?:UHD|HD)\s*(?:GRAPHICS\s*)?\d{3,4}|IRIS\s+XE(?:\s+MAX)?|(?:ARC\s+)?[AB]\d{3}M?|ARC\s+(?:GRAPHICS\s+)?\d{3}[VT])" +
        @"(?=\b|\d{1,2}\s*GB)", RegexOptions.CultureInvariant);
    private static readonly Dictionary<string, int> Tiers = BuildTiers();
    private static readonly Regex Alternatives = new(@"\b(?:OR|ODER|OU|O|OF(?!\s+\d)|ИЛИ|АБО|LUB|VEYA)\b|[;/|、]|或|,(?!\d)", RegexOptions.CultureInvariant);
    private static readonly Regex RangeEnd = new(@"\bTO\s+(?:(?:NVIDIA|GEFORCE|ATI|AMD|RADEON|INTEL)\s+)*$", RegexOptions.CultureInvariant);

    private static Dictionary<string, int> BuildTiers()
    {
        string[] tiers =
        {
            "GEFORCE3",
            "GEFORCE6800 GEFORCE7600 GEFORCE8600 RADEONX850 RADEONX1600 RADEONX1650 RADEONHD3000",
            "RADEONX1800 RADEONX1950 HD3000 HD4000 HD4400 HD4600 GT610 GT630 GT710",
            "HD520 HD530 HD5500 HD620 HD630 UHD600 UHD610 UHD620 UHD630 GT730 VEGA3 RADEON610M GEFORCE8800 GEFORCE9600 GEFORCE9800 RADEONHD3800 RADEONHD3850 RADEONHD3870",
            "UHD730 UHD750 UHD770 GT740 GTX260 GTS450 GTX460 GTX550 GTX550TI RADEONHD4800 RADEONHD4850 RADEONHD4870 RADEONHD4890 RADEONHD5750 RADEONHD5770 RADEONHD6770 RADEONHD7750 R7250 VEGA5 VEGA6 VEGA7 VEGA9 VEGA10",
            "GT1030 GTX470 GTX560 GTX560TI GTX650 GTX750 RADEONHD5850 RADEONHD5870 RADEONHD6850 RADEONHD7770 RADEONHD7790 R7250X R7260X R7360 RX550 VEGA8 VEGA11 IRISXE IRISXEMAX RADEON660M RADEON740M RADEON840M",
            "GTX570 GTX580 GTX650TI GTX660 GTX750TI GTX950 GTX960M RADEONHD6970 RADEONHD7850 RADEONHD7870 R7265 R7370 R9270 R9270X RX460 RX560 RADEON760M RADEON860M A350M",
            "GTX660TI GTX670 GTX680 GTX760 GTX960 GTX1050 GTX1050M RADEONHD7950 RADEONHD7970 R9280 R9280X R9285 R9380 RADEON680M RADEON780M RADEON880M ARC130T A370M",
            "GTX770 GTX1050TI GTX1050TIM GTX1630 GTX1650M GTX1650TIM RX470 RX560X R9380X RADEON890M ARC130V ARC140V ARC140T A380",
            "GTX780 GTX970 GTX1060-3GB GTX1650 RX570 RX6400 R9290 R9390 RTX2050M",
            "GTX780TI GTX980 GTX1060 GTX1060M GTX1650SUPER RTX3050M RTX3050TIM RTX3050-6GB RX480 RX580 RX590 RX5500XT RX6500XT R9290X R9390X B370",
            "GTX980TI GTX1070 GTX1070M GTX1660 GTX1660SUPER GTX1660TI GTX1660TIM RTX3050 RTX2060M RTX2070M RX5600M VEGA56 B390",
            "GTX1070TI GTX1080 RTX2060 RTX3060M RTX4050M RX5600XT RX5700 RX6600M VEGA64 A580",
            "GTX1080TI RTX2060SUPER RTX2070 RTX3060 RTX3070M RTX5050M RX5700XT RX6600 RX6650M RX7600M A750",
            "RTX2070SUPER RTX2080 RTX3060TI RTX4060 RTX4060M RTX3070TIM RTX3080M RTX5050 RX6600XT RX6650XT RX7600 RX7600XT RX6700 RX6700M A770 B570 RADEON8050S",
            "RTX2080SUPER RTX3070 RTX4060TI RTX4070M RTX3080TIM RTX5060M RX6700XT RX6750XT RX6800M RX7600MXT RX9060 B580 RADEON8060S",
            "RTX2080TI RTX3070TI RTX5060 RTX5070M RX6800 RX7700XT RX9060XT",
            "RTX3080 RTX4070 RTX5060TI RTX4080M RTX5070TIM RX6800XT RX7800XT",
            "RTX3080TI RTX3090 RTX4070SUPER RTX4090M RTX5080M RX6900XT RX6950XT RX7900GRE",
            "RTX3090TI RTX4070TI RTX5070 RTX5090M RX7900XT RX9070",
            "RTX4070TISUPER RTX4080 RTX4080SUPER RTX5070TI RX7900XTX RX9070XT",
            "RTX5080",
            "RTX4090",
            "RTX5090"
        };
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < tiers.Length; i++)
            foreach (var key in tiers[i].Split(' ')) result.Add(key, i);
        return result;
    }

    internal static bool HasDedicatedMemory(string name) =>
        Regex.IsMatch(Normalise(name), @"\b(?:GTX?|RTX|RX\s*\d|ARC\s+(?:PRO\s+)?(?!B3[79]0\b)[AB]\d|IRIS\s+XE\s+MAX|R[579]\s+\d|VEGA\s*(?:56|64)|RADEON\s+PRO\s+W\d)");

    internal static bool IsIntegrated(string name) =>
        Regex.IsMatch(Normalise(name).Trim(), @"^(?:AMD\s+)?(?:RADEON\s+(?:GRAPHICS|[6789]\d{2}M|80[56]0S)|(?:RADEON\s+)?(?:RX\s+)?VEGA\s*(?:[1-9]|1[01]))(?:\s+MOBILE)?(?:\s+(?:GRAPHICS|GFX))?$" +
            @"|^INTEL\s+(?:(?:U?HD|IRIS(?:\s+(?:XE|PLUS|PRO))?)\s+GRAPHICS|ARC(?:\s+GRAPHICS)?\s+(?:\d{3}[VT]|B3[79]0)(?:\s+(?:GPU|GRAPHICS))?|ARC\s+GRAPHICS|GRAPHICS)(?:\s+\d+)?$");

    internal static string ResolveAdapter(string name, string cpu)
    {
        if (!Regex.IsMatch(Normalise(name).Trim(), @"^(?:AMD\s+)?RADEON\s+(?:VEGA\s+)?(?:MOBILE\s+)?(?:GRAPHICS|GFX)$")) return name;
        var model = Regex.Match(Normalise(cpu), @"\b(?:[2-8]\d{3}(?:U|HS|H|HX|G|GE|GT)|Z[12] EXTREME|Z1|" +
            @"HX (?:PRO )?[34]7[05]|AI (?:[579]|MAX\+?) (?:PRO )?\d{3})\b").Value.Replace("PRO ", "");
        return model switch
        {
            "7840U" or "7840HS" or "7940HS" or "8840U" or "8840HS" or "8845HS" or "8945HS" or "8700G" or "Z1 EXTREME" => "AMD Radeon 780M",
            "7640U" or "7640HS" or "8640U" or "8645HS" or "8600G" => "AMD Radeon 760M",
            "6800U" or "6800H" or "6800HS" or "6900HS" or "6900HX" or "6980HX" or "7735U" or "7735HS" => "AMD Radeon 680M",
            "6600U" or "6600H" or "7535U" or "7535HS" => "AMD Radeon 660M",
            "7320U" or "7520U" => "AMD Radeon 610M",
            "2400G" or "2400GE" or "3400G" or "3400GE" or "3780U" => "AMD Radeon Vega 11",
            "2700U" or "3700U" or "3750H" => "AMD Radeon Vega 10",
            "3580U" => "AMD Radeon Vega 9",
            "2200G" or "2200GE" or "2500U" or "2600H" or "3200G" or "3200GE" or "3500U" or "3550H"
                or "4700G" or "4700GE" or "4750G" or "4750GE" or "4800U" or "4900H" or "4900HS"
                or "5700U" or "5700G" or "5700GE" or "5750G" or "5750GE" or "5800U" or "5800H" or "5800HS" or "5825U"
                or "5850U" or "5875U" or "5900HS" or "5900HX" or "5980HX" or "5980HS" or "7730U" => "AMD Radeon Vega 8",
            "4600G" or "4600GE" or "4650G" or "4650GE" or "4700U" or "4750U" or "4800H" or "4800HS"
                or "5500U" or "5500GT" or "5600U" or "5600H" or "5600HS" or "5600G" or "5600GE" or "5600GT"
                or "5625U" or "5650U" or "5650G" or "5650GE" or "5675U" or "7530U" => "AMD Radeon Vega 7",
            "2300U" or "3300U" or "4300G" or "4300GE" or "4350G" or "4350GE" or "4500U" or "4600U" or "4600H"
                or "4650U" or "5300U" or "5300G" or "5300GE" or "5350G" or "5350GE" or "5400U" or "5425U"
                or "5450U" or "5475U" or "7330U" => "AMD Radeon Vega 6",
            "4300U" or "4450U" => "AMD Radeon Vega 5",
            "2200U" or "3200U" => "AMD Radeon Vega 3",
            "Z1" => "AMD Radeon 740M",
            "AI 5 340" or "AI 5 430" or "AI 5 435" or "AI 7 445" => "AMD Radeon 840M",
            "AI 7 350" or "AI 7 450" => "AMD Radeon 860M",
            "AI 9 365" or "AI 9 465" => "AMD Radeon 880M",
            "HX 370" or "HX 375" or "HX 470" or "HX 475" or "Z2 EXTREME" => "AMD Radeon 890M",
            "AI MAX 385" or "AI MAX 390" => "AMD Radeon 8050S",
            "AI MAX+ 395" => "AMD Radeon 8060S",
            _ => name
        };
    }

    private static string Normalise(string value) => value.ToUpperInvariant().Replace("(TM)", "").Replace("(R)", "")
        .Replace("®", "").Replace("™", "").Replace("RX VEGA", "VEGA");

    private static string Key(Match match, string text, double? vram)
    {
        if (match.Groups["geforce"] is { Success: true } geforce) return "GEFORCE" + geforce.Value;
        if (match.Groups["ati"] is { Success: true } ati) return ati.Value switch
        {
            "1800" => "RADEONX1800",
            _ when ati.Value.StartsWith('X') => "RADEON" + ati.Value,
            _ => "RADEONHD" + ati.Value
        };
        if (match.Groups["rx"] is { Success: true } rx) return "RX" + Regex.Replace(rx.Value, @"\s+", "");
        if (match.Groups["r9"] is { Success: true } r9) return "R9" + r9.Value;
        var key = match.Groups["prefix"].Success ? match.Groups["prefix"].Value + match.Groups["number"].Value + match.Groups["suffix"].Value
            : match.Groups["gtx"].Success ? "GTX" + match.Groups["gtx"].Value + match.Groups["suffix"].Value
            : Regex.Replace(match.Value, @"[\s-]|GRAPHICS", "");
        if (key == "GT450") return "GTS450";
        if (key.StartsWith("HD") && !Tiers.ContainsKey(key) && !text.Contains("INTEL")) key = "RADEON" + key;
        if (key.StartsWith("RADEONVEGA")) key = key[6..];
        if (key.StartsWith("ARC") && key[3] is 'A' or 'B') key = key[3..];
        if (Regex.IsMatch(key, @"^\d{3,4}[MS]$") && !text.Contains("GEFORCE") && !text.Contains("NVIDIA")) key = "RADEON" + key;
        if ((key.StartsWith("RTX") || key.StartsWith("GTX")) && !key.EndsWith("M") &&
            (Regex.IsMatch(text, @"\b(?:LAPTOP|NOTEBOOK|(?<!NON[ -])MOBILE|MAX[ -]?Q)\b") ||
             !Tiers.ContainsKey(key) && Tiers.ContainsKey(key + "M"))) key += "M";
        if (key == "GTX1060" && vram is > 0 and <= 3.1) return "GTX1060-3GB";
        if (key == "RTX3050" && vram is > 0 and <= 6.1) return "RTX3050-6GB";
        return key;
    }

    private static readonly Regex DirectX = new(@"\b(?:DIRECT\s*(?:X|3D)|DX|D3D)\s*(?:VERSION\s*)?(?<version>8(?:\.1)?|9(?:\.0)?[ABC]?|10(?:\.[01])?|11(?:\.[01])?)\b(?!\.\d)", RegexOptions.CultureInvariant);
    private static readonly Regex DirectX12 = new(@"\b(?:DIRECT\s*(?:X|3D)|DX|D3D)\s*(?:VERSION\s*)?12(?:\.0)?\b(?!\.\d|\s+ULTIMATE)", RegexOptions.CultureInvariant);
    private static readonly Regex ShaderModel = new(@"\b(?:SHADER\s*MODEL|SM)\s*(?<model>\d(?:[._]\d)?)\b", RegexOptions.CultureInvariant);

    private static readonly Regex OpenGl = new(@"\bOPEN\s*GL\s*(?:VERSION\s*)?(?<version>\d(?:\.\d+)?)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Svga = new(
        @"^\s*S(?:UPER)?[ -]?VGA(?:[ -]COMPATIBLE)?(?:\s+(?:GRAPHICS|VIDEO|DISPLAY))?(?:\s+(?:CARD|ADAPT[OE]R))?" +
        @"(?:\s+WITH\s+\d{1,4}\s*[MG]I?B(?:\s+(?:V?RAM|VIDEO (?:RAM|MEMORY)))?)?(?:\s+OR\s+(?:BETTER|HIGHER))?\.?\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex PciGraphics = new(@"\bPCI\s+(?:VIDEO|GRAPHICS)\s+(?:CARD|ADAPTOR|ADAPTER)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Discrete = new(@"\b(?:DISCRETE|DEDICATED)\s+(?:NON[- ]MOBILE\s+)?(?:GPU|GRAPHICS(?:\s+CARD)?|VIDEO CARD)\b(?!\s+MEMORY)", RegexOptions.CultureInvariant);
    private static readonly Regex RayTracing = new(@"\b(?:HARDWARE[- ]+)?(?:RAY[- ]?TRACING|DXR)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool RequiresRayTracing(string text)
    {
        if (!RayTracing.IsMatch(text)) return false;
        return !Regex.IsMatch(text, @"\b(?:OPTIONAL|DISABLED|OFF|WITHOUT|NOT REQUIRED|NOT NEEDED)\b") &&
            Regex.IsMatch(text, @"\b(?:HARDWARE|REQUIRED|REQUIRES|CAPABLE|MUST|SUPPORT|ENABLED|ON)\b");
    }

    private static bool? RayTracingSupport(GameDeviceSpecs device, string name, string spec)
    {
        if (spec.Contains("HARDWARE") && Regex.IsMatch(name, @"\bGTX\s*\d")) return false;
        if (device.Direct3D12 is { Supported: false }) return false;
        if (device.Direct3D12?.RayTracing is bool supported) return supported;
        if (Regex.IsMatch(name, @"\b(?:RTX\s*\d|RX\s*[679]\d{3}|INTEL ARC|RADEON (?:[6789]\d{2}M|80[56]0S))")) return true;
        if (Regex.IsMatch(name, @"\b(?:VEGA|RADEON HD|RX\s*(?:[45]\d{2}|5\d{3})\b|INTEL (?:U?HD|IRIS)|GTX?\s*\d)")) return false;
        return null;
    }

    private const string GraphicsApi = @"(?:(?:DIRECT\s*(?:X|3D)|DX|D3D|OPEN\s*GL|SHADER\s*MODEL|SM)\s*(?:VERSION\s*)?\d{1,2}(?:[._]\d)?[ABC]?\b)";
    private const string GraphicsApis = GraphicsApi + @"(?:\s*(?:AND|[,&])\s*" + GraphicsApi + @")?";
    private static readonly Regex MandatoryFeatures = new(
        @"\b(?:(?:REQUIRES?|MUST SUPPORT|NEEDS?)\s+(?<api>" + GraphicsApis + @")|(?<!OR )(?<api>" + GraphicsApis +
        @")\s+(?:SUPPORT\s+)?(?:(?:IS|ARE)\s+)?REQUIRED)\b", RegexOptions.CultureInvariant);

    private static string FeatureRequirements(string text)
    {
        if (!Models.IsMatch(text)) return text;
        return MandatoryFeatures.Match(text).Groups["api"].Value;
    }

    private static bool NeedsShaderQuery(string version) => version is "5.1" or "5_1" || version.StartsWith('6');

    internal static bool RequiresDirect3D12(string? requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement) || requirement.Length > 2048) return false;
        var text = Normalise(requirement);
        if (RequiresRayTracing(text)) return true;
        var features = FeatureRequirements(text);
        return DirectX12.IsMatch(features) || NeedsShaderQuery(ShaderModel.Match(features).Groups["model"].Value);
    }

    internal static bool RequiresFeatureLevel(string? requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement) || requirement.Length > 2048) return false;
        var text = FeatureRequirements(Normalise(requirement));
        if (DirectX.IsMatch(text) || PciGraphics.IsMatch(text) || Svga.IsMatch(text)) return true;
        return ShaderModel.Match(text) is { Success: true } shader && !NeedsShaderQuery(shader.Groups["model"].Value);
    }

    private static bool? SupportsOpenGl(string gpu, string version)
    {
        if (!Regex.IsMatch(version, @"^(?:1(?:\.[0-5])?|2(?:\.[01])?|3(?:\.[0-3])?)$")) return null;
        var name = Normalise(gpu);
        if (Regex.IsMatch(name, @"\bINTEL\s+HD GRAPHICS (?:2000|3000)\b"))
            return version is not ("3.2" or "3.3");
        if (Regex.IsMatch(name, @"\bGEFORCE\s+[67]\d{3}")) return !version.StartsWith('3');
        if (Regex.IsMatch(name, @"\b(?:(?:GTS?|GTX|RTX)\s*-?\s*\d|GEFORCE\s+[89]\d{3}|RX\s*\d|VEGA(?=\b|\d)|" +
            @"RADEON\s+(?:R[579]|HD\s*[2-8]\d{3}|[6789]\d{2}M|80[56]0S)|INTEL\s+(?:UHD|IRIS|ARC|HD GRAPHICS \d{3,4}))"))
            return true;
        return null;
    }

    private static bool? CompareFeatures(GameDeviceSpecs device, string spec, double? ram, bool discrete, bool rayTracing)
    {
        if (Regex.IsMatch(spec, @"\b(?:NVIDIA|GEFORCE|AMD|RADEON|INTEL|RTX|GTX|RX|ARC)\b")) return null;
        var directX12 = DirectX12.IsMatch(spec) && !DirectX.IsMatch(spec);
        if (directX12 && device.Direct3D12?.Supported != true) return device.Direct3D12?.Supported;

        FeatureLevel? required = DirectX.Match(spec).Groups["version"].Value switch
        {
            "11.1" => FeatureLevel.Level_11_1,
            "11" or "11.0" => FeatureLevel.Level_11_0,
            "10.1" => FeatureLevel.Level_10_1,
            "10" or "10.0" => FeatureLevel.Level_10_0,
            "9.0C" or "9C" => FeatureLevel.Level_9_3,
            "" => null,
            _ => FeatureLevel.Level_9_1
        };
        var shader = ShaderModel.Match(spec).Groups["model"].Value.Replace('_', '.');
        if (NeedsShaderQuery(shader))
        {
            if (device.Direct3D12 is not { } features) return null;
            if (!features.Supported) return false;
            if (features.ShaderModel == 0) return null;
            var model = shader == "5.1" ? (int)Vortice.Direct3D12.ShaderModel.Model5_1 :
                (int)Vortice.Direct3D12.ShaderModel.Model6_0 + (shader.Length == 1 ? 0 : shader[2] - '0');
            if ((int)features.ShaderModel < model) return false;
            directX12 = true;
        }
        else if (shader.Length > 0)
        {
            var shaderLevel = shader switch
            {
                "3" or "3.0" => FeatureLevel.Level_9_3,
                "4" or "4.0" => FeatureLevel.Level_10_0,
                "4.1" => FeatureLevel.Level_10_1,
                "5" or "5.0" => FeatureLevel.Level_11_0,
                _ => (FeatureLevel?)null
            };
            if (shaderLevel == null) return null;
            if (required == null || shaderLevel > required) required = shaderLevel;
        }
        var amount = GameMemory.Gigabytes(spec);
        if (required == null && amount is > 0 and <= 0.0625 && PciGraphics.IsMatch(spec)) required = FeatureLevel.Level_9_1;
        if (required != null)
        {
            if (device.GraphicsLevel is not { } level) return null;
            if (level < required) return false;
        }
        if (OpenGl.Match(spec) is { Success: true } gl)
        {
            var supported = SupportsOpenGl(device.Gpu, gl.Groups["version"].Value);
            if (supported != true) return supported;
        }
        else if (required == null && !directX12 && !discrete && !rayTracing)
        {
            if (!Svga.IsMatch(spec)) return null;
            if (device.GraphicsLevel == null)
            {
                var name = Normalise(device.Gpu);
                var model = Models.Match(name);
                if (!model.Success || !Tiers.ContainsKey(Key(model, name, device.VramGb))) return null;
            }
        }
        if (amount is not double needed) return true;
        var memory = spec.Contains("DEDICATED") ? device.VramGb : device.GraphicsMemory(ram);
        return memory.HasValue ? memory >= needed : null;
    }

    internal static bool? Compare(GameDeviceSpecs device, GameSystemSpec requirement)
    {
        if (string.IsNullOrWhiteSpace(device.Gpu) || string.IsNullOrWhiteSpace(requirement.Gpu) || requirement.Gpu.Length > 2048) return null;
        var spec = Normalise(requirement.Gpu);
        if (spec.Contains("BELOW MINIMUM"))
            spec = Regex.Replace(spec, @"\([^()]*\bBELOW MINIMUM\b[^()]*\)", "");
        var name = Normalise(device.Gpu);
        var discrete = spec.Contains("INTEGRATED GPUS NOT SUPPORTED") ||
            spec.Contains("INTEL INTEGRATED GRAPHICS CARDS ARE NOT SUPPORTED") && name.StartsWith("INTEL", StringComparison.Ordinal) ||
            Discrete.IsMatch(spec) && !Regex.IsMatch(spec, @"\b(?:OR INTEGRATED|INTEGRATED OR|NOT REQUIRED|OPTIONAL)\b");
        if (discrete && device.IsIntegrated == true) return false;
        if (discrete && Regex.IsMatch(spec, @"\bNON[- ]MOBILE\b") &&
            Regex.IsMatch(name, @"\b(?:LAPTOP|MOBILE|NOTEBOOK|MAX[- ]Q)\b|\d{3,4}M(?:\s*XT)?\b")) return false;
        var rayTracing = RequiresRayTracing(spec);
        var supported = rayTracing ? RayTracingSupport(device, name, spec) : true;
        if (supported == false) return false;
        if (discrete && device.IsIntegrated == null) supported = null;
        var options = Models.Matches(spec);
        if (options.Count == 0)
            return supported & CompareFeatures(device, spec, GameMemory.Gigabytes(requirement.Ram), discrete, rayTracing);

        var mandatory = MandatoryFeatures.Match(spec).Groups["api"].Value;
        if (mandatory.Length > 0) supported &= CompareFeatures(device, mandatory, null, false, false);
        if (supported == false) return false;
        return supported & CompareModels(device, requirement, spec, name, options);
    }

    private static bool HasSeparateMemoryLimits(string spec, string prefix, MatchCollection options)
    {
        if (options.Count < 2 || Regex.IsMatch(prefix, @"\b(?:REQUIRED|MINIMUM|AT LEAST|WITH)\b")) return false;
        int start = options[0].Index + options[0].Length;
        var separator = Alternatives.Match(spec, start, options[^1].Index - start);
        return separator.Success && GameMemory.Gigabytes(spec[(separator.Index + separator.Length)..]) != null;
    }

    private static bool? CompareModels(GameDeviceSpecs device, GameSystemSpec requirement, string spec, string name, MatchCollection options)
    {
        var memory = device.GraphicsMemory(GameMemory.Gigabytes(requirement.Ram));
        var prefix = spec[..options[0].Index];
        var tail = spec[(options[^1].Index + options[^1].Length)..];
        var sharedRequirement = Regex.Match(tail, @"\b(?:GPU\s*RAM|VRAM|VIDEO MEMORY)\s*:.*|" +
            @"[,;]\s*\d+(?:[.,]\d+)?\s*[MG]I?B\s*(?:OF\s+)?(?:V?RAM|VIDEO MEMORY)\b|[,;]\s*\d[^,;]*(?:VRAM|VIDEO MEMORY)\s+REQUIRED\b");
        var common = sharedRequirement.Success ? sharedRequirement.Value
            : tail.Contains("FOR EITHER") || tail.Contains("FOR BOTH") ||
              tail.Contains("SHADER MODEL") && GameMemory.Gigabytes(spec[..options[^1].Index]) == null ? tail
            : GameMemory.Gigabytes(prefix) != null &&
              !HasSeparateMemoryLimits(spec, prefix, options) ? prefix : "";
        var minimumMemory = GameMemory.Gigabytes(common);
        if ((common.Contains("DEDICATED") ? device.VramGb : memory) < minimumMemory) return false;

        var model = Models.Match(name);
        if (!model.Success) return null;
        var deviceKey = Key(model, name, device.VramGb);
        var ranked = Tiers.TryGetValue(deviceKey, out var performance);
        if (deviceKey is "VEGA6" or "VEGA8" && Regex.IsMatch(device.Cpu, @"\b[23]\d{3}[UH]\b", RegexOptions.IgnoreCase))
            performance--;

        var unknown = false;
        int start = 0;
        for (int index = 0; index < options.Count; index++)
        {
            var current = options[index];
            var end = index + 1 < options.Count ? options[index + 1].Index : spec.Length;
            var after = current.Index + current.Length;
            var split = index + 1 < options.Count ? Alternatives.Match(spec, after, end - after) : Match.Empty;
            var stop = split.Success ? split.Index : end;
            var before = start;
            start = split.Success ? split.Index + split.Length : end;
            if (index > 0 && RangeEnd.IsMatch(spec[(options[index - 1].Index + options[index - 1].Length)..current.Index])) continue;
            var variant = spec[before..stop];
            var requiredVram = GameMemory.Gigabytes(spec[before..current.Index]) ?? GameMemory.Gigabytes(spec[after..stop]);
            var needed = Math.Max(requiredVram ?? 0, minimumMemory ?? 0);
            var available = variant.Contains("DEDICATED") || common.Contains("DEDICATED") ? device.VramGb : memory;
            if (available < needed) continue;
            var key = Key(current, variant, requiredVram);
            if (key != deviceKey)
            {
                if (!ranked || !Tiers.TryGetValue(key, out var requiredPerformance))
                {
                    unknown = true;
                    continue;
                }
                if (performance < requiredPerformance) continue;
            }
            if (needed == 0 || available != null) return true;
            unknown = true;
        }
        if (unknown) return null;
        foreach (var variant in Alternatives.Split(spec))
            if (!Models.IsMatch(variant) && Regex.IsMatch(variant, @"\b(?:INTEL|NVIDIA|GEFORCE|RADEON|AMD|ARC)\b") &&
                !variant.Contains("EQUIVALENT") && !Regex.IsMatch(variant, @"\bRADEON\s+HD\s*[4567]XXX\b")) return null;
        return false;
    }
}
