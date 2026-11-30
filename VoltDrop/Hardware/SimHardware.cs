using VoltDrop.Core;

namespace VoltDrop.Hardware;

/// <summary>Модель процессора для режима --demo и автотестов. К настоящему железу не обращается.</summary>
public sealed class SimHardware : IHardware, IStress, IErrorMonitor
{
    readonly Random _random = new(7);
    readonly Dictionary<int, uint> _mailbox;
    ulong _power = 253UL << 3 | 1UL << 15 | (253UL << 3 | 1UL << 15) << 32;
    int _delta;
    int _watts = 253;

    public int FailsAtMv { get; init; } = -70;
    /// <summary>С этого смещения скорость падает, как при срабатывании CEP.</summary>
    public int SlowAtMv { get; init; } = -1000;
    /// <summary>Модель UVP: запись принимается и читается обратно, но напряжение не меняется.</summary>
    public bool Uvp { get; init; }
    public double SecondsScale { get; init; } = 1;
    /// <summary>То же для замеров «было/стало».</summary>
    public double BenchScale { get; init; }
    public string? OpenError { get; init; }
    public bool FailRestore { get; set; }
    /// <summary>Чужая нагрузка: каждый второй замер ниже на эту долю.</summary>
    public double Noise { get; init; }
    int _runs;
    public Action? BeforeWrite { get; set; }
    public Action<int>? OnTest { get; set; }
    public int BaseRaw { get; init; }

    public int OpenCount { get; private set; }
    public int Writes { get; private set; }
    public int Delta => _delta;
    public int Watts => _watts;
    public uint BootId { get; set; } = 1;
    public string MachineId { get; set; } = "Демо";
    public string? OffsetBlocked { get; init; }
    public string? PowerBlocked { get; init; }

    public SimHardware(int baseRaw = 0)
    {
        BaseRaw = baseRaw;
        _mailbox = new()
        {
            [OcMailbox.Core] = OcMailbox.WithOffset(54, baseRaw),
            [OcMailbox.Ring] = OcMailbox.WithOffset(46, baseRaw),
        };
    }

    public string? Open()
    {
        OpenCount++;
        return OpenError;
    }

    public OriginalState ReadOriginal() => new() { BootId = BootId, Domains = new(_mailbox), PowerLimit = _power };

    public void SetOffset(OriginalState original, int deltaMv)
    {
        BeforeWrite?.Invoke();
        foreach (var (domain, data) in original.Domains)
            _mailbox[domain] = OcMailbox.WithOffset(data, OcMailbox.TargetRaw(data, deltaMv));
        _delta = deltaMv;
        Writes++;
    }

    public bool VerifyOffset(OriginalState original, int deltaMv) =>
        original.Domains.All(d => OcMailbox.GetOffsetRaw(_mailbox[d.Key]) == OcMailbox.TargetRaw(d.Value, deltaMv));

    public void SetPowerLimit(OriginalState original, int watts)
    {
        BeforeWrite?.Invoke();
        _power = PowerLimit.Lower(original.PowerLimit, watts, 3);
        _watts = watts;
        Writes++;
    }

    public bool VerifyPowerLimit(OriginalState original, int watts) => _watts == watts;

    public void Restore(OriginalState original)
    {
        if (FailRestore) throw new TuneException("Не удалось вернуть исходные значения.");
        foreach (var (domain, data) in original.Domains) _mailbox[domain] = data;
        _power = original.PowerLimit;
        _delta = 0;
        _watts = 253;
    }

    public List<VidSample> SampleVid(int milliseconds) =>
        Enumerable.Range(0, 40).Select(_ => new VidSample(54, 1.30 + (Uvp ? 0 : _delta) / 1000.0 + _random.NextDouble() * 0.001)).ToList();

    public Telemetry ReadTelemetry()
    {
        var watts = Math.Min(_watts, 240 + _delta * 0.5);
        return new(Math.Min(100, (int)(45 + watts / 5)), 100, watts, 1.30 + _delta / 1000.0, 53, false);
    }

    public async Task<StressResult> RunAsync(int seconds, string reference, Action<string> onPhase, CancellationToken ct)
    {
        OnTest?.Invoke(_delta);
        onPhase("Модель нагрузки");
        await Task.Delay((int)(seconds * 1000 * SecondsScale), ct);
        if (_delta <= FailsAtMv) return new(false, "Ошибка вычислений AVX2, логическое ядро 4", 0, "");
        var score = 1000 - _delta * 0.4;
        if (_delta <= SlowAtMv) score *= 0.8;
        if (_watts < 190) score *= 0.9;
        if (++_runs % 2 == 0) score *= 1 - Noise;
        return new(true, "", score, "A-B");
    }

    /// <summary>С этого смещения ошибается только замер, а стресс-тест проходит.</summary>
    public int BenchFailsAtMv { get; init; } = -1000;
    public Action<int>? OnBench { get; set; }

    public async Task<BenchResult> BenchmarkAsync(int seconds, Action<string> onPhase, CancellationToken ct)
    {
        OnBench?.Invoke(_delta);
        foreach (var phase in new[] { BenchKeys.Game, BenchKeys.Archive, BenchKeys.Single, BenchKeys.Max })
        {
            onPhase(phase);
            await Task.Delay((int)(seconds * 250 * BenchScale), ct);
        }
        if (_delta <= BenchFailsAtMv) return new("После распаковки файл не совпал с исходным", []);
        var speed = (1 - _delta * 0.0004) * (_watts < 190 ? 0.9 : 1) * (1 + _random.NextDouble() * 0.004);
        return new("", new()
        {
            [BenchKeys.Fps] = 240 * speed,
            [BenchKeys.LowFps] = 160 * speed,
            [BenchKeys.ArchiveSpeed] = 900 * speed,
            [BenchKeys.SingleSpeed] = 62 * speed,
            [BenchKeys.Gflops] = 1100 * speed,
        });
    }

    public string? ErrorsSince(DateTime utc) => null;

    public void Dispose() { }
}
