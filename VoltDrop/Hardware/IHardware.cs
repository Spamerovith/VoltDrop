using VoltDrop.Core;

namespace VoltDrop.Hardware;

public interface IHardware : IDisposable
{
    /// <summary>Первое обращение к драйверу; до него железо не трогается. null — успех, иначе причина отказа.</summary>
    string? Open();
    uint BootId { get; }
    /// <summary>CPU, плата, BIOS и микрокод одной строкой.</summary>
    string MachineId { get; }
    /// <summary>null — OC Mailbox читается; иначе причина, по которой снижать напряжение нельзя.</summary>
    string? OffsetBlocked { get; }
    /// <summary>null — лимиты мощности доступны; иначе причина отказа.</summary>
    string? PowerBlocked { get; }

    OriginalState ReadOriginal();
    /// <summary>Ставит «BIOS + delta» во всех доменах и сверяет чтением. При отказе бросает TuneException.</summary>
    void SetOffset(OriginalState original, int deltaMv);
    bool VerifyOffset(OriginalState original, int deltaMv);
    void SetPowerLimit(OriginalState original, int watts);
    bool VerifyPowerLimit(OriginalState original, int watts);
    void Restore(OriginalState original);
    /// <summary>Напряжение, которое запрашивает ядро 0 под лёгкой нагрузкой.</summary>
    List<VidSample> SampleVid(int milliseconds);
    Telemetry ReadTelemetry();
}

public interface IStress
{
    Task<StressResult> RunAsync(int seconds, string reference, Action<string> onPhase, CancellationToken ct);
    /// <summary>Набор замеров «было/стало», см. <see cref="BenchKeys"/>.</summary>
    Task<BenchResult> BenchmarkAsync(int seconds, Action<string> onPhase, CancellationToken ct);
}

public interface IErrorMonitor
{
    /// <summary>Аппаратные ошибки CPU (WHEA) с указанного момента; null — их не было.</summary>
    string? ErrorsSince(DateTime utc);
}
