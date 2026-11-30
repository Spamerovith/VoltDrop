using VoltDrop.Core;

namespace VoltDrop.Hardware;

/// <summary>MSR_PKG_POWER_LIMIT (0x610): PL1 в [14:0], PL2 в [46:32], биты включения 15 и 47, замок — 63.</summary>
public static class PowerLimit
{
    public const uint Msr = 0x610, UnitMsr = 0x606;

    public static bool IsLocked(ulong value) => value >> 63 != 0;

    /// <summary>Только опускает лимиты: если в BIOS включён более низкий, он остаётся.</summary>
    public static ulong Lower(ulong original, int watts, int unitShift)
    {
        if (watts < Limits.MinPowerW) throw new TuneException($"Лимит {watts} Вт слишком низкий.");
        var target = Math.Min((ulong)watts << unitShift, 0x7FFF);
        return LowerField(LowerField(original, 0, target), 32, target);
    }

    static ulong LowerField(ulong value, int shift, ulong target)
    {
        var current = value >> shift & 0x7FFF;
        var enabled = (value >> (shift + 15) & 1) != 0;
        if (enabled && current != 0 && current <= target) return value;
        return value & ~(0x7FFFUL << shift) | target << shift | 1UL << (shift + 15);
    }
}
