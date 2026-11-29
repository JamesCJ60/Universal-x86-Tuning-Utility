using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Universal_x86_Tuning_Utility.Scripts.Intel_Backend;

internal readonly record struct IntelVfPoint(int Index, int Ratio, int OffsetMillivolts);

internal sealed class IntelRegisterTuning
{
    private const uint PackageLimit = 0x610;
    private const uint RaplUnits = 0x606;
    private const uint PlatformInfo = 0xCE;
    private const uint TemperatureTarget = 0x1A2;
    private const uint OcMailbox = 0x150;
    private const uint PrefetchControl = 0x1A4;
    private const ulong Busy = 1UL << 63;
    private const uint OffsetMask = 0xFFE00000;
    private readonly Func<uint, ulong> read;
    private readonly Action<uint, ulong> write;

    internal IntelRegisterTuning(Func<uint, ulong> read, Action<uint, ulong> write)
    {
        this.read = read;
        this.write = write;
    }

    internal void SetPackageLimits(int? longWatts, int? shortWatts)
    {
        if ((!longWatts.HasValue && !shortWatts.HasValue) ||
            longWatts is <= 0 or > 509 || shortWatts is <= 0 or > 509 ||
            (longWatts.HasValue && shortWatts.HasValue && shortWatts < longWatts))
            throw new ArgumentException("Intel package limits must be positive and PL2 must be at least PL1 when both are supplied.");

        var current = read(PackageLimit);
        if ((current & Busy) != 0)
            throw new InvalidOperationException("The firmware has locked the Intel package power limits.");

        var units = 1UL << (int)(read(RaplUnits) & 0xF);
        ulong mask = 0, data = 0;
        AddLimit(longWatts, 0);
        AddLimit(shortWatts, 32);
        Update(PackageLimit, current, mask, data);

        void AddLimit(int? watts, int shift)
        {
            if (!watts.HasValue) return;
            var raw = (ulong)watts.Value * units;
            if (raw > 0x7FFF)
                throw new ArgumentException("The requested power limit cannot be represented in this processor's RAPL units.");
            mask |= 0xFFFFUL << shift;
            data |= (raw | 0x8000UL) << shift;
        }
    }

    internal int[] ReadRatios(uint address)
    {
        var value = read(address);
        var count = 0;
        while (count < 8 && ((value >> (count * 8)) & 0xFF) != 0) count++;
        var ratios = new int[count];
        for (int i = 0; i < count; i++) ratios[i] = (int)(value >> (i * 8) & 0xFF);
        return ratios;
    }

    internal void SetRatios(uint address, int[] ratios)
    {
        if (ratios.Length is < 1 or > 8)
            throw new ArgumentException("Enter between one and eight turbo ratio limits.");
        var current = read(address);
        ulong mask = 0, data = 0;
        for (int i = 0; i < ratios.Length; i++)
        {
            int shift = i * 8;
            if ((current >> shift & 0xFF) == 0)
                throw new NotSupportedException("That turbo ratio slot is not present on this processor.");
            if (ratios[i] is < 4 or > 83)
                throw new ArgumentException("Turbo ratios must be between 4 and 83.");
            mask |= 0xFFUL << shift;
            data |= (ulong)ratios[i] << shift;
        }
        Update(address, current, mask, data);
    }

    internal void SetUncoreRatios(int minimum, int maximum)
    {
        if (minimum < 4 || maximum > 83 || minimum > maximum)
            throw new ArgumentException("Uncore ratios must be between 4 and 83, with the minimum no higher than the maximum.");
        var current = read(0x620);
        if ((current & 0x7F) == 0 || (current >> 8 & 0x7F) == 0)
            throw new NotSupportedException("The package does not report programmable uncore ratios.");
        Update(0x620, current, 0x7F7F, (ulong)(maximum | minimum << 8));
    }

    internal bool HasUncoreRatios()
    {
        var current = read(0x620);
        return (current & 0x7F) != 0 && (current >> 8 & 0x7F) != 0;
    }

    internal bool HasGraphicsRatio() => (Mailbox(0x10, 1, 0) & 0xFF) != 0;

    internal bool HasWritableTemperatureOffset()
    {
        if ((read(PlatformInfo) & (1UL << 30)) == 0) return false;
        var target = read(TemperatureTarget);
        return (target & (1UL << 31)) == 0 && (target >> 16 & 0xFF) >= 40;
    }

    internal bool HasWritableLegacyVrCurrent()
    {
        var current = read(0x601);
        return (current & (1UL << 31)) == 0 && (current & 0x1FFF) != 0;
    }

    internal void ReadPrefetchControl() => read(PrefetchControl);

    internal void SetTemperatureOffset(int offset, bool wideField)
    {
        var current = read(TemperatureTarget);
        var max = (int)(current >> 16 & 0xFF);
        if (offset < 0 || offset > 63 || max - offset < 40)
            throw new ArgumentException("The TCC offset must leave a thermal target of at least 40 °C.");
        if ((read(PlatformInfo) & (1UL << 30)) == 0 || (current & (1UL << 31)) != 0)
            throw new NotSupportedException("The firmware does not allow writing the Intel thermal activation offset.");
        Update(TemperatureTarget, current, (wideField ? 0x7FUL : 0x3FUL) << 24, (ulong)offset << 24);
    }

    internal void SetLegacyVrCurrent(int amps)
    {
        var current = read(0x601);
        if ((current & (1UL << 31)) != 0 || (current & 0x1FFF) == 0)
            throw new NotSupportedException("The legacy Intel current limit is absent or locked by the firmware.");
        if (amps is < 1 or > 300)
            throw new ArgumentException("The Intel current limit must be between 1 and 300 A.");
        Update(0x601, current, 0x1FFF, (ulong)amps * 8);
    }

    internal void SetPrefetchDisableMask(int mask)
    {
        if (mask is < 0 or > 15)
            throw new ArgumentException("The P-core prefetch disable mask must be between 0 and 15.");
        Update(PrefetchControl, read(PrefetchControl), 0xF, (ulong)mask);
    }

    internal void SetDomainOffset(byte domain, int millivolts)
    {
        var current = Mailbox(0x10, domain, 0);
        var expected = EncodeOffset(millivolts);
        if ((current & OffsetMask) == expected) return;
        Mailbox(0x11, domain, 0, (current & ~OffsetMask) | expected);
        VerifyOffset(domain, 0, expected);
    }

    internal void SetGraphicsRatio(int ratio)
    {
        if (ratio is < 4 or > 83) throw new ArgumentException("Intel graphics ratios must be between 4 and 83.");
        const byte graphics = 1;
        var current = Mailbox(0x10, graphics, 0);
        if ((current & 0xFF) == 0) throw new NotSupportedException("The processor does not report a tunable graphics ratio.");
        if ((current & 0xFF) == (uint)ratio) return;
        Mailbox(0x11, graphics, 0, (current & ~0xFFu) | (uint)ratio);
        if ((Mailbox(0x10, graphics, 0) & 0xFF) != (uint)ratio)
            throw new InvalidOperationException("The firmware did not retain the requested Intel graphics ratio.");
    }

    internal List<IntelVfPoint> ReadPoints(byte domain)
    {
        var points = new List<IntelVfPoint>();
        for (byte index = 1; index <= 15; index++)
        {
            var result = TryMailbox(0x10, domain, index, 0, out var data);
            if (result != 0 || (data & 0xFF) == 0) break;
            points.Add(new IntelVfPoint(index, (int)(data & 0xFF), DecodeOffset(data)));
        }
        return points;
    }

    internal void SetPoints(byte domain, IReadOnlyList<(byte Index, int Millivolts)> points)
    {
        var existing = new uint[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var (index, millivolts) = points[i];
            if (index is < 1 or > 15) throw new ArgumentException("Intel V/F point numbers must be between 1 and 15.");
            EncodeOffset(millivolts);
            existing[i] = Mailbox(0x10, domain, index);
            if ((existing[i] & 0xFF) == 0)
                throw new NotSupportedException($"The firmware does not report Intel V/F point {index} on this domain.");
        }

        for (var i = 0; i < points.Count; i++)
        {
            var (index, millivolts) = points[i];
            var expected = EncodeOffset(millivolts);
            if ((existing[i] & OffsetMask) == expected) continue;
            Mailbox(0x11, domain, index, expected);
            VerifyOffset(domain, index, expected, existing[i] & 0xFF);
        }
    }

    private void VerifyOffset(byte domain, byte point, uint expected, uint? expectedRatio = null)
    {
        var observed = Mailbox(0x10, domain, point);
        if ((observed & OffsetMask) != expected || (expectedRatio.HasValue && (observed & 0xFF) != expectedRatio.Value))
            throw new InvalidOperationException("The firmware did not retain the requested Intel voltage offset. The setting may be locked.");
    }

    private static int DecodeOffset(uint data) =>
        (int)Math.Round((unchecked((int)data) >> 21) * (1000.0 / 1024));

    private static uint EncodeOffset(int millivolts)
    {
        if (millivolts is < -250 or > 250)
            throw new ArgumentException("Intel voltage offsets must be between -250 and 250 mV.");
        return unchecked((uint)((int)Math.Round(millivolts * (1024.0 / 1000), MidpointRounding.AwayFromZero) << 21));
    }

    private void Update(uint address, ulong current, ulong mask, ulong data)
    {
        var desired = (current & ~mask) | (data & mask);
        if (desired == current) return;
        write(address, desired);
        if ((read(address) & mask) != (desired & mask))
            throw new InvalidOperationException($"The firmware did not retain the requested Intel setting (MSR 0x{address:X}).");
    }

    private uint Mailbox(byte command, byte domain, byte selector, uint data = 0)
    {
        var status = TryMailbox(command, domain, selector, data, out var result);
        if (status != 0)
            throw new InvalidOperationException($"The Intel overclocking mailbox rejected the request (status 0x{status:X2}).");
        return result;
    }

    private byte TryMailbox(byte command, byte domain, byte selector, uint data, out uint result)
    {
        WaitForMailbox();
        write(OcMailbox, Busy | ((ulong)selector << 48) | ((ulong)domain << 40) | ((ulong)command << 32) | data);
        var response = WaitForMailbox();
        result = (uint)response;
        return (byte)(response >> 32);
    }

    private ulong WaitForMailbox()
    {
        long start = Stopwatch.GetTimestamp();
        do
        {
            var value = read(OcMailbox);
            if ((value & Busy) == 0) return value;
            Thread.Sleep(1);
        } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(75));
        throw new TimeoutException("The Intel overclocking mailbox did not become ready.");
    }
}
