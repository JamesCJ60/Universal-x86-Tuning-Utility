using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Intrinsics.X86;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameCpuPerformance
{
    internal const string DesktopReference = "https://www.tomshardware.com/reviews/cpu-hierarchy%2C4312.html";
    internal const string LegacyReference = "https://www.tomshardware.com/reviews/cpu-hierarchy%2C4312-2.html";
    internal const string MobileReference = "https://www.notebookcheck.net/Mobile-Processors-Benchmark-List.2436.0.html";

    private static readonly Regex Separators = new(@"\bpro\b|[^a-z0-9+]+", RegexOptions.CultureInvariant);
    private static readonly Regex SeparatedSuffix = new(@"(?<=\d)\s+(x3d|xt|x|g|u|h|hs|hx|hq|k|kf|ks|f|af)\b", RegexOptions.CultureInvariant);
    private static readonly Lazy<int> PhysicalCores = new(HardwareMonitoringService.ReadPhysicalCoreCount);
    private static readonly Lazy<(string? Name, int Mhz)> NominalClock = new(ReadNominalClock);
    private static readonly Regex ThreadCount = new(
        @"^(?<count>[1-9][0-9]{0,2})\s*(?:hardware\s+)?(?:cpu\s+)?threads?\b", RegexOptions.CultureInvariant);
    private static readonly Regex PcEra = new(
        @"^(?:any )?(?<year>19\d{2}|20\d{2})(?: era)? (?:pc|computer|processor|cpu)$", RegexOptions.CultureInvariant);
    private static readonly Regex EarlyProcessor = new(
        @"^(?:(?:intel )?(?:pentium ?(?:ii|iii|2|3)|pii|piii|(?<plain>pentium))|(?:amd )?athlon)(?: compatible)?(?: processor| cpu)?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex CoreRange = new(
        @"^\s*(?<minimum>.+?)\s+to\s+" +
        @"(?:[\w-]+\s*cores?\s+)?\d+(?:[.,]\d+)?\s*[gm]hz\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CoreOnly = new(
        @"^(?:(?:(?<vendor>intel|amd)|cpus?|processor|64 bit|x64)\s+)*(?<count>single|dual|two|quad|four|hexa|six|octa|eight|[1-9][0-9]?)\s*cores?" +
        @"(?:\s+(?:(?<vendor>intel|amd)|processor|cpu|64 bit|x64|at|running at))*(?:\s+from\s+(?<year>20[0-9]{2}))?$", RegexOptions.CultureInvariant);
    private static readonly Regex ClockOnly = new(
        @"^(?:(?<vendor>intel|amd)(?: (?:processor|cpu))?|(?:processor|cpu)(?: (?<vendor>intel|amd))?)?$", RegexOptions.CultureInvariant);
    private static readonly Regex Clock = new(@"\b(?<value>[0-9]{1,4}(?:[.,][0-9]{1,3})?)(?:\s*\+)?\s*(?<unit>[gm])hz\b(?:\s*\+)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string Instruction = @"(?<isa>sse ?2|avx(?: ?512f?| ?2)?)\b(?! \d)";
    private const string InstructionChoice = Instruction + "(?: or " + Instruction + ")*";
    private const string InstructionPrefix = @"(?:with|supporting|supports|requires?|must support|needs?) ";
    private const string InstructionSuffix = @"(?: instruction set| instructions?)?(?: support| capable| compatible)?";
    private static readonly Regex RequiredInstructions = new(
        @"\b(?:" + InstructionPrefix + "(?:support for )?" + InstructionChoice + InstructionSuffix +
        @"|(?<!optional )" + InstructionChoice + @"(?: capable| compatible|" + InstructionSuffix + @"(?: is)? required))\b" +
        @"(?<optional>(?: is)? (?:optional|recommended|not required)\b)?", RegexOptions.CultureInvariant);
    private static readonly Regex InstructionOnly = new(
        @"^(?:(?:intel(?: or)?|amd(?: or)?|cpu|processor|x86(?: 64)?|x64|64 bit) )*" +
        "(?:" + InstructionPrefix + ")?(?:support for )?" + InstructionChoice + InstructionSuffix +
        @"(?: cpu| processor)?(?: (?:is )?required| or better| or higher)?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex FamilyOnly = new(
        @"^(?:(?:processor|cpu) )?(?:(?:intel\s+)?(?:core\s*)?(?<family>i[3579])|(?:amd\s+)?(?<family>r\s*[3579]))" +
        @"(?:\s+(?:processor|cpu))?(?:\s+(?:or\s+)?(?:equivalent|better|higher|above|newer))?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Alternatives = new(
        @"[/;|、]|或|\b(?:or|oder|ou|o|или|або|lub|veya)\b|(?:,|\bof\b)(?=\s*(?:intel|amd|core|ryzen|i[3579]|r[3579])\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Models = new(
        @"\b(?:i[3579]\s*(?:cpu\s+)?\d{3,5}[a-z0-9]*|core\s+(?:ultra\s*)?[3579]\s*\d{3}[a-z0-9]*|" +
        @"r\s*(?:[3579]\s*)?\d{4}[a-z0-9]*|fx\s*\d{4}[a-z0-9]*|" +
        @"r\s*ai\s*(?:max\s*\+?|[3579]\s*(?:hx)?)\s*\d{3}|r\s*z[12](?:\s*(?:extreme|go|a))?|" +
        @"custom\s+apu\s+\d{4}|phenom\s*ii\s*x3\s*(?:b\d{2}|\d{3})|phenom\s*ii\s*x[46]\s*\d{3,4}t?|athlon\s+x4\s*\d{3}k?|" +
        @"athlon\s*64(?:\s*x2)?(?: dual core)?(?: processor)?\s*\d{4}|pentium\s*iv|" +
        @"(?<family>core\s*2\s*(?:duo|quad)|phenom\s*ii\s*x[46])(?!\s*(?:cpu\s*)?[a-z]{0,2}\d{3,5}[a-z]*\b(?!\s*[mg]hz\b))|" +
        @"[eq]\d{4}|[ng]\d{2,4}|i[3579]|r\s*[3579]|xeon|threadripper|opteron|pentium(?:\s*4)?|celeron|athlon|phenom|a(?:4|6|8|10|12)\s+\d{4})\b(?!\s*[mg]hz\b)",
        RegexOptions.CultureInvariant);
    private static readonly Dictionary<string, int> FamilyMinimums = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Tiers = BuildGamingTiers();
    private static readonly Dictionary<string, int> FamilyCeilings = new(StringComparer.Ordinal)
    {
        ["core2duo"] = Tiers["e8600"],
        ["core2quad"] = Tiers["q9650"],
        ["phenomiix4"] = Tiers["phenomiix4980"],
        ["phenomiix6"] = Tiers["phenomiix61100t"]
    };

    private static bool SupportsInstruction(Match requirement)
    {
        foreach (Capture option in requirement.Groups["isa"].Captures)
        {
            var supported = option.Value.Replace(" ", "") switch
            {
                "sse2" => Sse2.IsSupported,
                "avx" => Avx.IsSupported,
                "avx2" => Avx2.IsSupported,
                "avx512" or "avx512f" => Avx512F.IsSupported,
                _ => false
            };
            if (supported) return true;
        }
        return false;
    }

    internal static bool? Compare(string? deviceName, string? requirement)
    {
        if (string.IsNullOrWhiteSpace(deviceName) || string.IsNullOrWhiteSpace(requirement) ||
            deviceName.Length > 512 || requirement.Length > 2048) return null;

        if (requirement.Contains("SSE", StringComparison.OrdinalIgnoreCase) ||
            requirement.Contains("AVX", StringComparison.OrdinalIgnoreCase))
        {
            var normalised = Normalise(requirement).Trim();
            if (InstructionOnly.Match(normalised) is { Success: true } instructionOnly)
                return SupportsInstruction(instructionOnly);

            foreach (Match instruction in RequiredInstructions.Matches(normalised))
                if (!instruction.Groups["optional"].Success && !SupportsInstruction(instruction)) return false;
        }

        var device = Models.Match(Normalise(deviceName));
        if (device.Groups["family"].Success) device = device.NextMatch();
        var deviceKey = Key(device);
        bool ranked = Tiers.TryGetValue(deviceKey, out int available);
        bool recognised = false, unknown = false;
        bool vendorClocks = requirement.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
            requirement.Contains("AMD", StringComparison.OrdinalIgnoreCase);
        var sharedCores = Match.Empty;
        foreach (var alternative in Alternatives.Split(requirement))
        {
            var precedingCores = sharedCores;
            sharedCores = Match.Empty;
            var text = Normalise(alternative).Trim();
            if (PcEra.Match(text) is { Success: true } era)
            {
                int year = int.Parse(era.Groups["year"].Value, CultureInfo.InvariantCulture);
                if (year <= 2003 && X86Base.X64.IsSupported) return true;
                int released = ProcessorSpecs(deviceKey).Year;
                if (released >= year) return true;
                if (released == 0) unknown = true;
                else recognised = true;
                continue;
            }
            if (text.Contains("thread") && ThreadCount.Match(text) is { Success: true } threads)
            {
                if (Environment.ProcessorCount < int.Parse(threads.Groups["count"].Value, CultureInfo.InvariantCulture))
                {
                    recognised = true;
                    continue;
                }
                text = text[threads.Length..].TrimStart();
                if (text.Length == 0) return true;
            }
            var specification = alternative;
            if (text.Contains(" to ") && CoreRange.Match(alternative) is { Success: true } range)
                specification = range.Groups["minimum"].Value;
            var clock = text.Contains("hz") ? Clock.Match(specification) : Match.Empty;
            var description = clock.Success ? Normalise(specification.Remove(clock.Index, clock.Length)).Trim() : text;
            if (EarlyProcessor.Match(description) is { Success: true } early && (ranked || X86Base.X64.IsSupported) &&
                (clock.Success ? Megahertz(clock) is > 0 and <= 1400 : !early.Groups["plain"].Success)) return true;
            var match = FamilyOnly.Match(description);
            var legacy = description is "athlon ii" or "amd athlon ii" or "phenom ii" or "amd phenom ii";
            if (match.Success)
            {
                var family = match.Groups["family"].Value.Replace(" ", "");
                bool sameFamily = deviceKey.StartsWith(family, StringComparison.Ordinal) &&
                    (family[0] == 'i' || deviceKey.Length == 2 || Regex.IsMatch(deviceKey, @"^r[3579]\d{4}"));
                if (!sameFamily)
                {
                    if (!ranked || !FamilyMinimums.TryGetValue(family, out int minimum))
                    {
                        unknown = true;
                        continue;
                    }
                    if (available < minimum)
                    {
                        recognised = true;
                        continue;
                    }
                }
            }
            else if (legacy && (!ranked || available < FamilyCeilings["phenomiix6"]))
            {
                unknown = true;
                continue;
            }
            var cores = description.Contains("core") ? CoreOnly.Match(description) : Match.Empty;
            var speed = clock.Success ? ClockOnly.Match(description) : Match.Empty;
            if (cores.Success || match.Success || legacy || speed.Success)
            {
                var vendor = (cores.Success ? cores : speed).Groups["vendor"];
                if (vendorClocks && vendor.Success)
                {
                    if (cores.Success && clock.Success) sharedCores = cores;
                    else if (speed.Success && precedingCores.Success && precedingCores.Groups["vendor"].Value != vendor.Value)
                        cores = precedingCores;
                    if (!MatchesVendor(vendor.Value, deviceName, deviceKey)) continue;
                }
                var result = MeetsCoreRequirement(cores, clock, deviceName, deviceKey, available);
                if (result == true) return true;
                if (result == false) recognised = true;
                else unknown = true;
                continue;
            }
            foreach (Match option in Models.Matches(text))
            {
                var key = Key(option);
                if (!ranked)
                {
                    if (key == deviceKey && Regex.IsMatch(key, @"\d{3}")) return true;
                    unknown = true;
                    continue;
                }
                if (option.Groups["family"].Success)
                {
                    if (available >= FamilyCeilings[key]) return true;
                    unknown = true;
                    continue;
                }
                if (!Tiers.TryGetValue(key, out int required))
                {
                    unknown = true;
                    continue;
                }
                if (available >= required) return true;
                recognised = true;
            }
        }
        return recognised && !unknown ? false : null;
    }

    private static bool MatchesVendor(string vendor, string deviceName, string key)
    {
        if (deviceName.Contains(vendor, StringComparison.OrdinalIgnoreCase)) return true;
        return vendor == "amd"
            ? key.StartsWith('r') || key.StartsWith("fx", StringComparison.Ordinal)
            : key.StartsWith('i') || key.StartsWith("core", StringComparison.Ordinal);
    }

    private static bool? MeetsCoreRequirement(Match cores, Match clock, string deviceName, string key, int tier)
    {
        var count = cores.Groups["count"].Value;
        var required = count switch
        {
            "" => 0,
            "single" => 1,
            "dual" or "two" => 2,
            "quad" or "four" => 4,
            "hexa" or "six" => 6,
            "octa" or "eight" => 8,
            _ => int.Parse(count, CultureInfo.InvariantCulture)
        };
        if (required > 0)
        {
            int available = PhysicalCores.Value;
            if (available <= 0) return null;
            if (available < required) return false;
        }
        var (year, boost) = ProcessorSpecs(key);
        if (cores.Groups["year"] is { Success: true } released)
        {
            if (year == 0) return null;
            if (year < int.Parse(released.Value, CultureInfo.InvariantCulture)) return false;
        }
        if (!clock.Success) return true;
        var mhz = Megahertz(clock);
        if (mhz <= 0) return null;
        if (boost > 0) return boost >= mhz;
        if (required <= 4 && mhz <= 3000 && tier > FamilyCeilings[required <= 2 ? "core2duo" : "core2quad"]) return true;
        if (Megahertz(Clock.Match(deviceName)) >= mhz) return true;
        var nominal = NominalClock.Value;
        return nominal.Mhz >= mhz && deviceName.Equals(nominal.Name, StringComparison.OrdinalIgnoreCase) ? true : null;
    }

    private static (string? Name, int Mhz) ReadNominalClock()
    {
        if (!OperatingSystem.IsWindows()) return default;
        try
        {
            using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (processor?.GetValue("~MHz") is int mhz && mhz > 0)
                return (processor.GetValue("ProcessorNameString")?.ToString()?.Trim(), mhz);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return default;
        }
        return default;
    }

    private static (int Year, int BoostMhz) ProcessorSpecs(string key) => key switch
    {
        "i76850k" => (2016, 3800),
        "i79700k" => (2018, 4900),
        "r53600" => (2019, 4200),
        "r73700x" => (2019, 4400),
        "r54500u" => (2020, 4000),
        "r74700u" => (2020, 4100),
        "r74800u" or "i51135g7" => (2020, 4200),
        "i510400" => (2020, 4300),
        "r55600x" => (2020, 4600),
        "i71165g7" => (2020, 4700),
        "i71185g7" => (2020, 4800),
        "i710700k" => (2020, 5100),
        "r35300u" => (2021, 3800),
        "r55500u" => (2021, 4000),
        "r55600u" or "r55600h" or "r55600hs" => (2021, 4200),
        "r75700u" or "r5700u" => (2021, 4300),
        "r75800u" or "r75800h" or "r75800hs" or "i511400" => (2021, 4400),
        "r95900hx" or "r95900hs" => (2021, 4600),
        "r95980hx" or "r95980hs" => (2021, 4800),
        "i511600k" => (2021, 4900),
        "i712700k" => (2021, 5000),
        "r55625u" => (2022, 4300),
        "i512400" or "i51240p" => (2022, 4400),
        "r75825u" or "r56600u" => (2022, 4500),
        "r76800u" or "i71260p" => (2022, 4700),
        "i713700k" => (2022, 5400),
        "r77730u" => (2023, 4500),
        "r38440u" => (2023, 4700),
        "r77735u" => (2023, 4750),
        "r57540u" or "r57640u" or "r58540u" or "r58640u" or "r58640hs" => (2023, 4900),
        "i71360p" or "r58645hs" => (2023, 5000),
        "rz1extreme" or "r77840u" or "r78840u" or "r78840hs" or "r78845hs" => (2023, 5100),
        "r98945hs" => (2023, 5200),
        _ => default
    };

    private static double Megahertz(Match clock)
    {
        if (!double.TryParse(clock.Groups["value"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var frequency)) return 0;
        return clock.Groups["unit"].Value is "G" or "g" ? frequency * 1000 : frequency;
    }

    private static string Normalise(string text)
    {
        var words = Separators.Replace(text.ToLowerInvariant().Replace("(tm)", " ").Replace("(r)", " ").Replace("ryzen", "r"), " ");
        return SeparatedSuffix.Replace(words.Replace("r ai z2", "r z2"), "$1");
    }

    private static string Key(Match model)
    {
        var key = model.Value.Replace("cpu", "").Replace(" ", "");
        if (key == "pentiumiv") return "pentium4";
        if (key.StartsWith("athlon64", StringComparison.Ordinal)) return key.Replace("dualcore", "").Replace("processor", "");
        if (key.StartsWith('i') && key.EndsWith('f')) return key[..^1];
        if (key.StartsWith('r') && key.EndsWith("ge", StringComparison.Ordinal)) return key[..^1];
        return key;
    }

    private static Dictionary<string, int> BuildGamingTiers()
    {
        string[] groups =
        {
            "pentium4 athlon642800 athlon643000 athlon643200 athlon643400 athlon643500 athlon643700 athlon643800 athlon644000",

            "athlon64x23600 athlon64x23800 athlon64x24000 athlon64x24200 athlon64x24400 athlon64x24600 athlon64x24800 athlon64x25000 athlon64x25200 athlon64x25400 athlon64x25600 athlon64x26000 athlon64x26400 " +
            "e4300 e4400 e4500 e4600 e4700 e6300 e6400 e6600 e6700 e6750 e6850 e7200 e7300 e7400 e7500 e7600 e8200 e8400 e8500 e8600",

            "phenomiix3710 phenomiix3720 phenomiix3740 phenomiix3b73 phenomiix3b75 phenomiix3b77 i32100t " +
            "q6600 q6700 q8200 q8300 q8400 q9300 q9400 q9450 q9550 q9650 phenomiix4920 phenomiix4940 phenomiix4945 phenomiix4955 phenomiix4965 " +
            "i3530 i3540 i3550 i3560 i5750 i5760 i7920 i7930 i7940 i7950 i7960 i32100 i32120 i33220 i33240 i54010u i54200u i54300u",

            "i7860 i7870 i34130 i34150 i34160 i34170 i34330 i34360 i52300 i52310 i52320 i52400 i52500 i52500k i52550k i53330 i53450 i53470 i53550 i53570 i53570k " +
            "phenomiix4970 phenomiix4975 phenomiix4980 phenomiix61055t phenomiix61090t phenomiix61100t fx4100 fx4130 fx4170 fx4300 fx4350 fx6100 fx6200 fx6300 fx6350 " +
            "athlonx4740 athlonx4750k athlonx4760k athlonx4840 athlonx4860k athlonx4880k i55200u i56200u i56300u i57200u i57300u i75500u i76500u i77500u n95 n97 n100 n150",

            "i72600 i72600k i72700k i73770 i73770k i73820 i73930k i73960x i73970x i54430 i54440 i54460 i54570 i54590 i54670 i54670k i54690 i54690k i36100 i36300 i37100 i37300 g4560 " +
            "fx8100 fx8120 fx8150 fx8300 fx8320 fx8320e fx8350 fx8370 fx8370e fx9370 fx9590 r32200u r32300u r33200u r52500u r72700u " +
            "i56300hq i57300hq i58250u i58265u i78550u i78565u i510210u i51035g1 i71065g7 i31115g4",

            "i74770 i74770k i74790 i74790k i74820k i74930k i74960x i75775c i56400 i56500 i56600 i56600k i57400 i57500 i57600 i57600k i38100 i38300 i39100 i39300 " +
            "r31200 r31300x r51400 r51500x r32200g r52400g r52600h r33200g r53400g r33300u r53500u r53550h r53580u r73700u r73750h r73780u r34300u r37320u r57520u " +
            "i76700hq i77700hq i58300h i59300h i510300h i51035g7 i710510u i710710u customapu0405 customapu0932 rz2a",

            "i76700 i76700k i77700 i77700k i75820k i76800k i76850k i310100 i310105 i310300 " +
            "r51600 r51600x r51600af r71700 r71700x r71800x r52600 r52600x r72700 r72700x r33100 r34300g r34350g r34450u r54500u r54600u r54650u r74700u " +
            "r35300u r35400u r35425u r35450u r35475u r37330u " +
            "i78750h i79750h i710750h i51135g7 i71165g7 i71185g7 i31215u i31315u rz2go",

            "i58400 i58500 i58600 i58600k i59400 i59500 i59600 i59600k i78700 i78700k i78086k i79700 " +
            "i510400 i510500 i510600 i711370h i511400h i51235u i51335u i71255u i71355u core5120u core7150u " +
            "r33300x r53500 r53500x r53600 r53600x r53600xt r73700x r73800x r73800xt r93900 r93900x r93900xt r93950x r54500 r54600g " +
            "r54600h r54650g r74700g r74750g r74750u r74800h r74800hs r74800u r94900h r94900hs r35300g r35350g " +
            "r55500u r55600u r55625u r55650u r55675u r75700u r75800u r75825u r75850u r75875u r57530u r77730u",

            "i79700k i99900 i99900k i99900ks i510600k i710700 i710700k i910850k i910900 i910900k i511400 i511500 i511600 i511600k i312100 i313100 i314100 " +
            "r55500 r55500gt r55600g r55600gt r55650g r75700 r75700g r75750g r55600h r55600hs r75800h r75800hs r95900hs r95900hx r95980hs r95980hx r56600u r76800u r57535u r77735u " +
            "r56600h r76800h r76800hs r96900hs r96900hx r96980hx r57535hs r77735hs i711800h i711850h i911900h i911980hk i51240p i71260p i71280p i51340p i71360p " +
            "i512450h i512500h coreultra5125u coreultra7155u coreultra7165u rz1",

            "i711700 i711700k i911900 i911900k i512400 i512500 i512600 i513400 i514400 " +
            "r55600 r55600x r75700x r75800x r75800xt r95900x r95900xt r95950x r58500g r58600g r78700g " +
            "r57540u r57640u r57640hs r77840u r58540u r58640u r58640hs r58645hs r78840u r78840hs rz1extreme rz2 rai5340 rai7350 " +
            "i712650h i712700h i712800h i912900h i912900hk i513420h i513500h i514500hx i713620h i713700h i913900h " +
            "coreultra5125h coreultra5135h coreultra7155h coreultra7165h coreultra9185h coreultra5226v coreultra5228v coreultra5236v coreultra5238v " +
            "coreultra7256v coreultra7258v coreultra7266v coreultra7268v coreultra9288v",

            "i512600k i712700 i712700k i912900 i912900k i912900ks i513500 i513600 i514500 i514600 coreultra5225 " +
            "r55600x3d r75700x3d r75800x3d r57500f r57600 r57600x r77700 r77700x r97900 r97900x r97950x " +
            "r77840hs r97940hs r78845hs r98945hs r77745hx r97845hx r97945hx rai9365 rai9hx370 rai9hx375 raimax385 raimax390 raimax+395 rz2extreme " +
            "i712800hx i912900hx i713650hx i713700hx i713800h i714650hx i714700hx i913900hx i913950hx i913980hx i914900hx " +
            "coreultra5225h coreultra5235h coreultra7255h coreultra7265h coreultra9285h",

            "i513600k i514600k i713700 i713700k i714700 i714700k i913900 i913900k i913900ks i914900 i914900k i914900ks " +
            "coreultra5245k coreultra7265 coreultra7265k coreultra9285 coreultra9285k coreultra7275hx coreultra9285hx " +
            "r59600 r59600x r79700x r99900x r99950x r97945hx3d r99955hx",

            "r57600x3d r77800x3d r97900x3d r97950x3d r99900x3d r99955hx3d",

            "r79800x3d r79850x3d r99950x3d"
        };
        var tiers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int tier = 0; tier < groups.Length; tier++)
        {
            foreach (string model in groups[tier].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                tiers.Add(model, tier);
                if (model[0] is 'i' or 'r' && char.IsDigit(model[1]) && char.IsDigit(model[2]))
                    FamilyMinimums.TryAdd(model[..2], tier);
                if (model.Length >= 6 && model[0] == 'r' && char.IsDigit(model[1]))
                    tiers.TryAdd(model.Remove(1, 1), tier);
            }
        }
        return tiers;
    }
}
