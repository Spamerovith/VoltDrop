using System.Diagnostics;
using System.Runtime.InteropServices;
using VoltDrop.Core;

namespace VoltDrop.Hardware;

/// <summary>Настоящее железо. Все обращения идут с ядра 0 (на гибридных CPU это P-ядро) и по одному.</summary>
public sealed class IntelHardware(SystemInfo system) : IHardware
{
    readonly PawnIo _io = new();
    readonly object _lock = new();
    OcMailbox _mailbox = null!;
    int _powerShift = 3, _energyShift = 14;
    uint _lastEnergy;
    long _lastEnergyTime;
    bool _open;

    public uint BootId => SystemInfo.BootId;
    public string MachineId => system.MachineId;
    public string? OffsetBlocked { get; private set; } = "Драйвер ещё не открыт.";
    public string? PowerBlocked { get; private set; } = "Драйвер ещё не открыт.";

    public string? Open() => OnCore0(() =>
    {
        if (_open) return null;
        if (!system.IsIntel) return "Поддерживаются только процессоры Intel.";
        if (!system.IsAdmin) return "Запусти VoltDrop от имени администратора: без этих прав драйвер недоступен.";
        if (_io.Open() is { } error) return error;

        _mailbox = new OcMailbox(_io.Read, _io.Write);
        try
        {
            var units = _io.Read(PowerLimit.UnitMsr);
            _powerShift = (int)(units & 0xF);
            _energyShift = (int)(units >> 8 & 0x1F);
            PowerBlocked = PowerLimit.IsLocked(_io.Read(PowerLimit.Msr)) ? "Лимиты мощности заблокированы в BIOS до перезагрузки." : null;
        }
        catch (TuneException e) { PowerBlocked = e.Message; }

        try
        {
            var core = _mailbox.Read(OcMailbox.Core);
            _mailbox.Read(OcMailbox.Ring);
            OffsetBlocked = OcMailbox.IsFixedVoltage(core)
                ? "В BIOS задано фиксированное напряжение. Переключи его в режим Auto или Offset."
                : null;
        }
        catch (TuneException e)
        {
            OffsetBlocked = e.Message + (system.VbsRunning ? " Сейчас работает VBS: гипервизор Windows может сам закрывать регистр 0x150." : "");
        }
        _open = true;
        return null;
    });

    public OriginalState ReadOriginal() => OnCore0(() =>
    {
        var result = new OriginalState { BootId = BootId };
        if (OffsetBlocked is null)
        {
            result.Domains[OcMailbox.Core] = _mailbox.Read(OcMailbox.Core);
            result.Domains[OcMailbox.Ring] = _mailbox.Read(OcMailbox.Ring);
            // Отдельный домен E-ядер есть только на гибридных CPU. Отказ или пустой множитель — домена нет.
            try
            {
                var e = _mailbox.Read(OcMailbox.ECore);
                if ((e & 0xFF) is >= 8 and <= 80 && !OcMailbox.IsFixedVoltage(e)) result.Domains[OcMailbox.ECore] = e;
            }
            catch (TuneException) { }
        }
        if (PowerBlocked is null) result.PowerLimit = _io.Read(PowerLimit.Msr);
        return result;
    });

    public void SetOffset(OriginalState original, int deltaMv) => OnCore0(() =>
    {
        if (OffsetBlocked is { } reason) throw new TuneException(reason);
        if (!original.Domains.ContainsKey(OcMailbox.Core) || !original.Domains.ContainsKey(OcMailbox.Ring))
            throw new TuneException("Не сохранены исходные значения напряжения.");
        // Сначала считаем всё, потом пишем: выход за предел не оставит домены в разнобое.
        var targets = original.Domains.ToDictionary(d => d.Key, d => OcMailbox.WithOffset(d.Value, OcMailbox.TargetRaw(d.Value, deltaMv)));
        foreach (var (domain, data) in targets)
        {
            var status = _mailbox.Write(domain, data);
            if (status == 0) continue;
            if (domain != OcMailbox.ECore) throw OcMailbox.Rejected("запись", domain, status);
            original.Domains.Remove(domain); // домен E-ядер читается, но не настраивается
        }
        if (!OffsetMatches(original, deltaMv))
            throw new TuneException("Процессор не сохранил новое напряжение. Обычно это Undervolt Protection, OC Lock или VBS.");
        return true;
    });

    public bool VerifyOffset(OriginalState original, int deltaMv) => OnCore0(() => OffsetMatches(original, deltaMv));

    bool OffsetMatches(OriginalState original, int deltaMv) => original.Domains.All(d =>
        OcMailbox.GetOffsetRaw(_mailbox.Read(d.Key)) == OcMailbox.TargetRaw(d.Value, deltaMv));

    public void SetPowerLimit(OriginalState original, int watts) => OnCore0(() =>
    {
        if (PowerBlocked is { } reason) throw new TuneException(reason);
        if (original.PowerLimit == 0) throw new TuneException("Не сохранены исходные лимиты мощности.");
        _io.Write(PowerLimit.Msr, PowerLimit.Lower(original.PowerLimit, watts, _powerShift));
        if (!PowerMatches(original, watts)) throw new TuneException("Процессор не сохранил новый лимит мощности.");
        return true;
    });

    public bool VerifyPowerLimit(OriginalState original, int watts) => OnCore0(() => PowerMatches(original, watts));

    bool PowerMatches(OriginalState original, int watts)
    {
        const ulong limits = 0x7FFFUL | 1UL << 15 | 0x7FFFUL << 32 | 1UL << 47;
        return ((_io.Read(PowerLimit.Msr) ^ PowerLimit.Lower(original.PowerLimit, watts, _powerShift)) & limits) == 0;
    }

    public void Restore(OriginalState original) => OnCore0(() =>
    {
        // Каждую часть возвращаем независимо: сбой одной не должен помешать остальным.
        var errors = new List<string>();
        void Attempt(Action action)
        {
            try { action(); }
            catch (TuneException e) { errors.Add(e.Message); }
        }

        foreach (var (domain, data) in original.Domains)
            Attempt(() =>
            {
                if (OcMailbox.GetOffsetRaw(_mailbox.Read(domain)) == OcMailbox.GetOffsetRaw(data)) return;
                var status = _mailbox.Write(domain, data);
                if (status != 0) throw OcMailbox.Rejected("возврат", domain, status);
                if (OcMailbox.GetOffsetRaw(_mailbox.Read(domain)) != OcMailbox.GetOffsetRaw(data))
                    throw new TuneException($"Исходное напряжение не вернулось (домен {domain}).");
            });
        if (original.PowerLimit != 0 && PowerBlocked is null)
            Attempt(() =>
            {
                if (_io.Read(PowerLimit.Msr) == original.PowerLimit) return;
                _io.Write(PowerLimit.Msr, original.PowerLimit);
                if (_io.Read(PowerLimit.Msr) != original.PowerLimit) throw new TuneException("Исходный лимит мощности не вернулся.");
            });
        if (errors.Count > 0) throw new TuneException(string.Join(" ", errors));
        return true;
    });

    public List<VidSample> SampleVid(int milliseconds) => OnCore0(() =>
    {
        var samples = new List<VidSample>();
        var clock = Stopwatch.StartNew();
        var sink = 1.0;
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            for (var i = 0; i < 20_000; i++) sink = sink * 1.0000001 + 0.0000001;
            var status = _io.Read(0x198);
            samples.Add(new VidSample((int)(status >> 8 & 0xFF), (status >> 32 & 0xFFFF) / 8192.0));
        }
        GC.KeepAlive(sink);
        return samples;
    });

    public Telemetry ReadTelemetry() => OnCore0(() =>
    {
        var tjMax = (int)(_io.Read(0x1A2) >> 16 & 0xFF);
        var thermal = _io.Read(0x1B1);
        var perf = _io.Read(0x198);
        var energy = (uint)_io.Read(0x611);
        var now = Stopwatch.GetTimestamp();
        var power = 0.0;
        if (_lastEnergyTime != 0)
            power = unchecked(energy - _lastEnergy) / (double)(1L << _energyShift) / Stopwatch.GetElapsedTime(_lastEnergyTime, now).TotalSeconds;
        (_lastEnergy, _lastEnergyTime) = (energy, now);
        return new Telemetry(tjMax - (int)(thermal >> 16 & 0x7F), tjMax, power,
            (perf >> 32 & 0xFFFF) / 8192.0, (int)(perf >> 8 & 0xFF), (thermal & 1) != 0);
    });

    T OnCore0<T>(Func<T> action)
    {
        lock (_lock)
        {
            Thread.BeginThreadAffinity();
            var previous = SetThreadAffinityMask(GetCurrentThread(), 1);
            try { return action(); }
            finally
            {
                if (previous != 0) SetThreadAffinityMask(GetCurrentThread(), previous);
                Thread.EndThreadAffinity();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock) _io.Dispose();
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);
}
