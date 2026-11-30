using VoltDrop.Core;

namespace VoltDrop.Hardware;

/// <summary>
/// Intel OC Mailbox (MSR 0x150). Старшие 32 бита — команда: бит 31 «выполнить/занят»,
/// [23:16] точка V/F, [15:8] домен, [7:0] код команды, а в ответе — код ошибки.
/// Данные команд 0x10 (чтение) и 0x11 (запись): [7:0] множитель, [19:8] целевое напряжение,
/// [20] режим (1 — фиксированное напряжение), [31:21] знаковое смещение с шагом 1/1024 В.
/// </summary>
public sealed class OcMailbox(Func<uint, ulong> read, Action<uint, ulong> write)
{
    public const uint Msr = 0x150;
    public const int Core = 0, Ring = 2, ECore = 5;
    const uint Busy = 0x8000_0000;
    const uint KeepMask = 0x001F_FFFF;

    public static int MvToRaw(int mv) => (int)Math.Round(mv * 1.024);
    public static double RawToMv(int raw) => raw / 1.024;

    public static int GetOffsetRaw(uint data) => (int)data >> 21;

    public static uint WithOffset(uint data, int raw)
    {
        if (raw is < -1024 or > 1023) throw new ArgumentOutOfRangeException(nameof(raw));
        return (data & KeepMask) | ((uint)raw << 21);
    }

    public static bool IsFixedVoltage(uint data) => (data >> 20 & 1) != 0;

    /// <summary>Новое смещение: исходное из BIOS плюс отрицательная поправка, с жёсткими пределами.</summary>
    public static int TargetRaw(uint original, int deltaMv)
    {
        if (deltaMv is > 0 or < Limits.MaxDropMv)
            throw new TuneException($"Смещение {deltaMv} мВ вне разрешённого диапазона.");
        var raw = GetOffsetRaw(original) + MvToRaw(deltaMv);
        if (deltaMv < 0 && raw < MvToRaw(Limits.MinAbsoluteMv))
            throw new TuneException("С учётом смещения из BIOS получается слишком низкое напряжение.");
        return raw;
    }

    public uint Read(int domain)
    {
        var (status, data) = Transact(0x10, domain, 0);
        return status == 0 ? data : throw Rejected("чтение", domain, status);
    }

    /// <summary>Возвращает код ответа: 0 — принято.</summary>
    public uint Write(int domain, uint data) => Transact(0x11, domain, data).Status;

    public static TuneException Rejected(string what, int domain, uint status) =>
        new($"Процессор отклонил {what} напряжения (домен {domain}, код 0x{status:X2}). Обычно это OC Lock или Undervolt Protection в BIOS.");

    (uint Status, uint Data) Transact(uint command, int domain, uint data)
    {
        WaitReady();
        write(Msr, (ulong)(Busy | (uint)domain << 8 | command) << 32 | data);
        var reply = WaitReady();
        return ((uint)(reply >> 32) & 0xFF, (uint)reply);
    }

    ulong WaitReady()
    {
        for (var i = 0; i < 1000; i++)
        {
            var value = read(Msr);
            if (((uint)(value >> 32) & Busy) == 0) return value;
            Thread.SpinWait(200);
        }
        throw new TuneException("OC Mailbox не отвечает: регистр постоянно занят.");
    }
}
