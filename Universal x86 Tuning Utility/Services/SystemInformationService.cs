using System;
using System.Collections.Generic;
using System.Management;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using static Universal_x86_Tuning_Utility.Scripts.Misc.GetSystemInfo;

namespace Universal_x86_Tuning_Utility.Services
{
    public interface ISystemInformationService
    {
        object MemoryTimings { get; }
        Task<SystemInformationState> ReadAsync();
        Task<string> ReadBatteryRateAsync();
    }
    public sealed class SystemInformationService : ISystemInformationService
    {
        public object MemoryTimings => null!;
        public async Task<SystemInformationState> ReadAsync()
        {
            var information = new SystemInformationState { RAMTimeVisibility = Visibility.Collapsed };
            await getCPUInfo(information);
            await getRAMInfo(information);
            getDeviceInfo(information);
            if (SystemInformation.PowerStatus.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery) getBatteryInfo(information);
            else information.BatteryVisibility = Visibility.Collapsed;

            return information;
        }
        public async Task<string> ReadBatteryRateAsync()
        {
            var rate = await Task.Run(() => GetSystemInfo.GetBatteryRate() / 1000);
            return $"{rate:0.##}W";
        }
        private async Task getCPUInfo(SystemInformationState information)
        {
            try
            {
                information.CPUVisibility = Visibility.Collapsed;
                using ManagementObjectSearcher searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT * FROM Win32_Processor");

                string name = "";
                string description = "";
                string manufacturer = "";
                int numberOfCores = 0;
                int numberOfLogicalProcessors = 0;
                double l2Size = 0;
                double l3Size = 0;
                string baseClock = "";
                string? firmware = null;

                await Task.Run(() =>
                {
                    firmware = PreZenSmu.ReadFirmwareVersion();
                    foreach (ManagementObject queryObj in searcher.Get())
                    {
                        name = queryObj["Name"]?.ToString() ?? "";
                        description = queryObj["Description"]?.ToString() ?? "";
                        manufacturer = queryObj["Manufacturer"]?.ToString() ?? "";
                        numberOfCores = Convert.ToInt32(queryObj["NumberOfCores"]);
                        numberOfLogicalProcessors = Convert.ToInt32(queryObj["NumberOfLogicalProcessors"]);
                        l2Size = Convert.ToDouble(queryObj["L2CacheSize"]) / 1024;
                        l3Size = Convert.ToDouble(queryObj["L3CacheSize"]) / 1024;
                        baseClock = queryObj["MaxClockSpeed"]?.ToString() ?? "";
                    }
                });

                information.ProcessorText = name;
                if (firmware != null)
                {
                    information.SmuFirmware = firmware;
                    information.SmuFirmwareVisibility = Visibility.Visible;
                }
                information.CaptionText = description;
                string codeName = GetSystemInfo.Codename();
                if (codeName != "") information.CodenameText = codeName;
                else
                {
                    information.CodenameVisibility = Visibility.Collapsed;
                    information.CodeVisibility = Visibility.Collapsed;
                }

                information.ProducerText = manufacturer;
                if (numberOfLogicalProcessors == numberOfCores) information.CoresText = numberOfCores.ToString();
                else information.CoresText = GetSystemInfo.getBigLITTLE(numberOfCores, l2Size);
                information.ThreadsText = numberOfLogicalProcessors.ToString();
                information.L3CacheText = $"{l3Size.ToString("0.##")} MB";

                uint sum = 0;
                foreach (uint number in GetSystemInfo.GetCacheSizes(CacheLevel.Level1)) sum += number;
                decimal total = sum;
                total = total / 1024;
                information.L1CacheText = $"{total.ToString("0.##")} MB";

                sum = 0;
                foreach (uint number in GetSystemInfo.GetCacheSizes(CacheLevel.Level2)) sum += number;
                total = sum;
                total = total / 1024;
                information.L2CacheText = $"{total.ToString("0.##")} MB";

                information.BaseClockText = baseClock.Length == 0 ? "" : $"{baseClock} MHz";

                information.InstructionsText = GetSystemInfo.InstructionSets();

                information.CPUVisibility = Visibility.Visible;
            }
            catch (ManagementException ex)
            {
                Serilog.Log.Debug(ex, "Could not read processor information");
            }
        }

        private async Task getRAMInfo(SystemInformationState information)
        {
            information.RAMVisibility = Visibility.Collapsed;
            double capacity = 0;
            int speed = 0;
            int type = 0;
            int width = 0;
            int slots = 0;
            var manufacturers = new List<string>();
            var models = new List<string>();

            try
            {
                using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT * FROM Win32_PhysicalMemory");
                await Task.Run(() =>
                {
                    foreach (ManagementObject queryObj in searcher.Get())
                    {
                        if (queryObj["Manufacturer"]?.ToString()?.Trim() is { Length: > 0 } manufacturer && !manufacturers.Contains(manufacturer))
                            manufacturers.Add(manufacturer);
                        if (queryObj["PartNumber"]?.ToString()?.Trim() is { Length: > 0 } model && !models.Contains(model))
                            models.Add(model);

                        capacity = capacity + Convert.ToDouble(queryObj["Capacity"]);
                        speed = Convert.ToInt32(queryObj["ConfiguredClockSpeed"]);
                        type = Convert.ToInt32(queryObj["SMBIOSMemoryType"]);
                        width = width + Convert.ToInt32(queryObj["DataWidth"]);
                        slots++;
                    }
                });

                if (slots == 0) return;
                if (Family.FAM == Family.RyzenFamily.StrixHalo) width = Math.Min(width, 256);
                else if (Family.FAM == Family.RyzenFamily.Mendocino) width = Math.Min(width, 64);
                else if (Family.FAM < Family.RyzenFamily.FireRange && Family.TYPE == Family.ProcessorType.Amd_Apu) width = Math.Min(width, 128);

                capacity = capacity / 1024 / 1024 / 1024;

                string DDRType = "";
                if (type == 20) DDRType = "DDR";
                else if (type == 21) DDRType = "DDR2";
                else if (type == 24) DDRType = "DDR3";
                else if (type == 26) DDRType = "DDR4";
                else if (type == 30) DDRType = "LPDDR4";
                else if (type == 34) DDRType = "DDR5";
                else if (type == 35) DDRType = "LPDDR5";
                else DDRType = LocalizationService.Format("Unknown ({0})", type);

                information.RAMText = $"{capacity} GB {DDRType} @ {speed} MT/s";
                information.RAMProducerText = string.Join(" / ", manufacturers);
                information.RAMModelText = string.Join(" / ", models);
                information.WidthText = $"{width} bit";
                information.SlotsText = $"{slots} × {width / slots} bit";

                information.RAMVisibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Could not read memory information");
            }
        }

        private void getDeviceInfo(SystemInformationState information)
        {
            information.DeviceNameText = GetSystemInfo.SystemName;
            information.DeviceModelText = GetSystemInfo.Product;
            information.DeviceProducerText = GetSystemInfo.Manufacturer;
        }

        private void getBatteryInfo(SystemInformationState information)
        {
            try
            {
                information.HealthText = $"{(GetSystemInfo.GetBatteryHealth() * 100).ToString("0.##")}%";
                information.CycleText = $"{GetSystemInfo.GetBatteryCycle()}";
                information.CapcityText = LocalizationService.Format("Full Charge: {0} mAh | Design: {1} mAh", GetSystemInfo.ReadFullChargeCapacity(), GetSystemInfo.ReadDesignCapacity());

                information.ChargeRateText = $"{(GetSystemInfo.GetBatteryRate() / 1000).ToString("0.##")}W";

            }
            catch
            {
                if (information.BatteryVisibility != Visibility.Collapsed) information.BatteryVisibility = Visibility.Collapsed;
            }
        }
    }
}
