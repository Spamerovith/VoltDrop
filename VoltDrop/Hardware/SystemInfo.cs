using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Principal;
using Microsoft.Win32;

namespace VoltDrop.Hardware;

/// <summary>Сведения о системе из реестра, CPUID и журналов Windows. Драйвер не нужен.</summary>
public sealed class SystemInfo
{
    public string Cpu { get; private init; } = "";
    public string Board { get; private init; } = "";
    public string Bios { get; private init; } = "";
    public uint Microcode { get; private init; }
    public bool IsIntel { get; private init; }
    public int Family { get; private init; }
    public int Model { get; private init; }
    public bool VbsRunning { get; private init; }
    public bool HvciRunning { get; private init; }
    public bool IsAdmin { get; private init; }

    public string MachineId => $"{Cpu}|{Board}|{Bios}|{Microcode:X}";

    /// <summary>Raptor Lake-S (B0) с микрокодом без полного набора исправлений Vmin Shift.</summary>
    public bool VminShiftRisk => IsIntel && Family == 6 && Model == 0xB7 && Microcode is > 0 and < 0x12B;

    public static SystemInfo Read()
    {
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        var (family, model) = FamilyModel();
        return new SystemInfo
        {
            Cpu = CleanCpu(cpu?.GetValue("ProcessorNameString") as string ?? "Неизвестный процессор"),
            IsIntel = cpu?.GetValue("VendorIdentifier") as string == "GenuineIntel",
            Microcode = ParseMicrocode(cpu?.GetValue("Update Revision") as byte[]),
            Board = bios?.GetValue("BaseBoardProduct") as string ?? "Неизвестная плата",
            Bios = $"{bios?.GetValue("BIOSVersion")} ({bios?.GetValue("BIOSReleaseDate")})",
            Family = family,
            Model = model,
            VbsRunning = IsVbsRunning(),
            HvciRunning = IsHvciRunning(),
            IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
        };
    }

    static string CleanCpu(string name) =>
        name.Replace("(R)", "").Replace("(TM)", "").Replace("13th Gen ", "").Replace("12th Gen ", "").Trim();

    /// <summary>Значение бывает на 4 байта (ревизия) и на 8 (ревизия в старшей половине).</summary>
    public static uint ParseMicrocode(byte[]? raw)
    {
        if (raw is null || raw.Length < 4) return 0;
        var low = BitConverter.ToUInt32(raw, 0);
        return low == 0 && raw.Length >= 8 ? BitConverter.ToUInt32(raw, 4) : low;
    }

    static (int, int) FamilyModel()
    {
        if (!X86Base.IsSupported) return (0, 0);
        var eax = X86Base.CpuId(1, 0).Eax;
        var family = eax >> 8 & 0xF;
        var model = eax >> 4 & 0xF;
        if (family is 6 or 15) model |= (eax >> 16 & 0xF) << 4;
        return (family, model);
    }

    /// <summary>Номер загрузки Windows из KUSER_SHARED_DATA: растёт при каждой полной загрузке.</summary>
    public static uint BootId => (uint)Marshal.ReadInt32(new IntPtr(0x7FFE02C4));

    static bool IsHvciRunning()
    {
        // SYSTEM_CODEINTEGRITY_INFORMATION: { Length, Options }, 0x400 — HVCI включён.
        var info = new uint[] { 8, 0 };
        return NtQuerySystemInformation(103, info, 8, out _) == 0 && (info[1] & 0x400) != 0;
    }

    static bool IsVbsRunning()
    {
        // SYSTEM_ISOLATED_USER_MODE_INFORMATION: бит 0 — безопасное ядро запущено.
        var info = new uint[4];
        return NtQuerySystemInformation(165, info, 16, out _) == 0 && (info[0] & 1) != 0;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, [In, Out] uint[] info, int length, out int returned);

    /// <summary>Сколько раз за период ПК перезагрузился без штатного завершения. -1 — журнал не прочитан.</summary>
    public static int UnexpectedReboots(int days) => Count(
        $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41) and TimeCreated[timediff(@SystemTime) <= {days * 86_400_000L}]]]");

    static int Count(string query)
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query));
            var n = 0;
            while (reader.ReadEvent() is { } e) { e.Dispose(); n++; }
            return n;
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException) { return -1; }
    }
}

public sealed class WheaMonitor : IErrorMonitor
{
    public string? ErrorsSince(DateTime utc)
    {
        // ID 17 — исправленные ошибки PCIe, к напряжению ядер они не относятся.
        var query = "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (EventID!=17) and " +
                    $"TimeCreated[@SystemTime>='{utc:yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query));
            using var e = reader.ReadEvent();
            return e is null ? null : $"Windows записала аппаратную ошибку (WHEA {e.Id})";
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException)
        {
            throw new Core.TuneException("Не удалось прочитать журнал WHEA, без него стабильность не проверить.");
        }
    }
}
