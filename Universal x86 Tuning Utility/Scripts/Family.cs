using Microsoft.Win32;
using RyzenSmu;
using System;
using System.Diagnostics;
using System.Runtime.Intrinsics.X86;

namespace Universal_x86_Tuning_Utility.Scripts
{
    public class Family
    {
        public enum RyzenFamily
        {
            Unknown = -1,
            SummitRidge,
            PinnacleRidge,
            RavenRidge,
            Dali,
            Pollock,
            Picasso,
            FireFlight,
            Matisse,
            Renoir,
            Lucienne,
            VanGogh,
            Mendocino,
            Vermeer,
            Cezanne_Barcelo,
            Rembrandt,
            Raphael,
            DragonRange,
            PhoenixPoint,
            PhoenixPoint2,
            HawkPoint,
            HawkPoint2,
            SonomaValley,
            GraniteRidge,
            FireRange,
            StrixHalo,
            StrixPoint,
            KrackanPoint,
            KrackanPoint2,
            Medusa1,
            Medusa2,
            OlympicRidge,
            K8,
            K10,
            K12,
            K16,
            Carrizo,
            BristolRidge,
            StoneyRidge,
            Vishera,
        }

        public static RyzenFamily FAM = RyzenFamily.Unknown;

        public enum ProcessorType
        {
            Unknown = -1,
            Amd_Apu,
            Amd_Desktop_Cpu,
            Amd_Laptop_Cpu,
            Intel,
        }

        public static ProcessorType TYPE = ProcessorType.Unknown;
        public static string CPUName = "";
        public static int CPUFamily = 0, CPUModel = 0, CPUStepping = 0;
        internal static int PackageType { get; private set; } = -1;

        public static bool IsPreZen => IsPreZenFamily(FAM);
        public static bool IsZen => IsZenFamily(FAM);
        public static bool IsSmu8 => IsSmu8Family(FAM);
        public static bool UsesSmu => IsZen || IsSmu8;
        public static bool SupportsPowerLimits => UsesSmu || TYPE == ProcessorType.Intel;

        internal static bool IsSmu8Family(RyzenFamily family) => family is
            RyzenFamily.Carrizo or RyzenFamily.BristolRidge or RyzenFamily.StoneyRidge;

        internal static bool IsPreZenFamily(RyzenFamily family) => family is
            RyzenFamily.K8 or RyzenFamily.K10 or RyzenFamily.K12 or RyzenFamily.K16 or RyzenFamily.Vishera || IsSmu8Family(family);

        internal static bool IsZenFamily(RyzenFamily family) => family is >= RyzenFamily.SummitRidge and <= RyzenFamily.OlympicRidge;

        public static void setCpuFamily(bool configureSmu = true)
        {
            string identifier = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
            string vendor = "";
            CPUName = identifier;
            try
            {
                using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                CPUName = processor?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? identifier;
                vendor = processor?.GetValue("VendorIdentifier")?.ToString()?.Trim() ?? "";
            }
            catch (Exception error)
            {
                Debug.WriteLine(error.Message);
            }

            if (X86Base.IsSupported)
            {
                var id = X86Base.CpuId(0, 0);
                vendor = (id.Ebx, id.Edx, id.Ecx) switch
                {
                    (0x68747541, 0x69746E65, 0x444D4163) => "AuthenticAMD",
                    (0x756E6547, 0x49656E69, 0x6C65746E) => "GenuineIntel",
                    _ => ""
                };
                (CPUFamily, CPUModel, CPUStepping) = DecodeSignature(X86Base.CpuId(1, 0).Eax);
            }
            else
            {
                var words = identifier.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int ReadField(string field)
                {
                    int index = Array.IndexOf(words, field) + 1;
                    return index > 0 && index < words.Length && int.TryParse(words[index].TrimEnd(','), out int value) ? value : 0;
                }
                CPUFamily = ReadField("Family");
                CPUModel = ReadField("Model");
                CPUStepping = ReadField("Stepping");
            }

            FAM = vendor == "AuthenticAMD" ? IdentifyAmd(CPUFamily, CPUModel, CPUName) : RyzenFamily.Unknown;
            TYPE = vendor == "GenuineIntel" ? ProcessorType.Intel : AmdProcessorType(FAM);
            PackageType = IsSmu8 && X86Base.IsSupported
                ? (X86Base.CpuId(unchecked((int)0x80000001), 0).Ebx >> 28) & 15 : -1;
            if (configureSmu) Addresses.setAddresses();
        }

        internal static (int Family, int Model, int Stepping) DecodeSignature(int signature)
        {
            int family = (signature >> 8) & 0xF;
            int model = (signature >> 4) & 0xF;
            if (family is 6 or 0xF) model |= (signature >> 12) & 0xF0;
            if (family == 0xF) family += (signature >> 20) & 0xFF;
            return (family, model, signature & 0xF);
        }

        internal static ProcessorType AmdProcessorType(RyzenFamily family) => family switch
        {
            RyzenFamily.Unknown => ProcessorType.Unknown,
            RyzenFamily.K8 or RyzenFamily.K10 or RyzenFamily.Vishera or RyzenFamily.SummitRidge or
            RyzenFamily.PinnacleRidge or RyzenFamily.Matisse or RyzenFamily.Vermeer or RyzenFamily.Raphael or
            RyzenFamily.GraniteRidge or RyzenFamily.OlympicRidge => ProcessorType.Amd_Desktop_Cpu,
            _ => ProcessorType.Amd_Apu
        };

        internal static RyzenFamily IdentifyAmd(int family, int model, string name) => (family, model) switch
        {
            (0x0F, _) => RyzenFamily.K8,
            (0x10, _) => RyzenFamily.K10,
            (0x12, _) => RyzenFamily.K12,
            (0x15, 0x02) => RyzenFamily.Vishera,
            (0x15, 0x60) => RyzenFamily.Carrizo,
            (0x15, 0x65) => RyzenFamily.BristolRidge,
            (0x15, 0x70) => RyzenFamily.StoneyRidge,
            (0x16, _) => RyzenFamily.K16,
            (0x17, 1) => RyzenFamily.SummitRidge,
            (0x17, 8) => RyzenFamily.PinnacleRidge,
            (0x17, 17 or 18) => RyzenFamily.RavenRidge,
            (0x17, 24) => RyzenFamily.Picasso,
            (0x17, 32) when name.Contains("15e") || name.Contains("15Ce") || name.Contains("20e") => RyzenFamily.Pollock,
            (0x17, 32) => RyzenFamily.Dali,
            (0x17, 80) => RyzenFamily.FireFlight,
            (0x17, 96) => RyzenFamily.Renoir,
            (0x17, 104) => RyzenFamily.Lucienne,
            (0x17, 113) => RyzenFamily.Matisse,
            (0x17, 144 or 145) => RyzenFamily.VanGogh,
            (0x17, 160) => RyzenFamily.Mendocino,
            (0x19, 33) => RyzenFamily.Vermeer,
            (0x19, 63 or 68) => RyzenFamily.Rembrandt,
            (0x19, 80) => RyzenFamily.Cezanne_Barcelo,
            (0x19, 97) => name.Contains("HX") ? RyzenFamily.DragonRange : RyzenFamily.Raphael,
            (0x19, 116) => RyzenFamily.PhoenixPoint,
            (0x19, 120) => RyzenFamily.PhoenixPoint2,
            (0x19, 117) => RyzenFamily.HawkPoint,
            (0x19, 124) => RyzenFamily.HawkPoint2,
            (0x1A, 68) => name.Contains("HX") ? RyzenFamily.FireRange : RyzenFamily.GraniteRidge,
            (0x1A, 96) => RyzenFamily.KrackanPoint,
            (0x1A, 104) => RyzenFamily.KrackanPoint2,
            (0x1A, 32 or 36) => RyzenFamily.StrixPoint,
            (0x1A, 112) => RyzenFamily.StrixHalo,
            (0x1A, >= 128 and <= 135) => RyzenFamily.Medusa1,
            (0x1A, >= 136 and <= 143) => RyzenFamily.OlympicRidge,
            (0x1A, >= 224 and <= 227) => RyzenFamily.Medusa2,
            _ => RyzenFamily.Unknown
        };
    }
}
