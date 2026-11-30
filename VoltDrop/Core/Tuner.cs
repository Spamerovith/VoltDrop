using VoltDrop.Hardware;

namespace VoltDrop.Core;

/// <param name="Planned">Длительность текущего теста.</param>
/// <param name="After">Сколько максимум займут тесты после него.</param>
/// <param name="IsMeasure">Это замер для таблицы, а не новая ступень подбора.</param>
public sealed record TuneProgress(string Title, TuneMode Mode, int Value, TimeSpan Planned, TimeSpan After, bool IsMeasure = false);

public static class TunePlan
{
    public static readonly int[] PowerPercents = [90, 80, 70, 60, 50];
    /// <summary>Замер «было/стало»: два прогона по минуте, их расхождение даёт погрешность.</summary>
    public const int BenchSeconds = 60, BenchRuns = 2;
    public static readonly TimeSpan Measure = TimeSpan.FromSeconds(BenchSeconds * BenchRuns);

    public static int Steps(TuneSettings s, TuneMode mode) =>
        mode == TuneMode.Power ? PowerPercents.Length : -s.LimitMv / s.StepMv;

    /// <summary>Верхняя оценка: замеры на стоке и в конце, два заводских теста, все шаги и контрольный тест двойной длины. Если ПК нестабилен раньше, выйдет быстрее.</summary>
    public static TimeSpan Max(TuneSettings s, TuneMode mode) =>
        Measure * 2 + TimeSpan.FromSeconds((double)s.TestSeconds * (2 + Steps(s, mode) + (mode == TuneMode.Offset ? 2 : 0)));
}

/// <summary>
/// Пошаговый подбор. Перед каждой записью в процессор на диск попадает, что сейчас проверяется,
/// поэтому после зависания известно и опасное, и последнее стабильное значение.
/// </summary>
public sealed class Tuner(IHardware hw, IStress stress, IErrorMonitor errors, StateStore store, int settleMs = 1500)
{
    /// <summary>Допустимая потеря скорости. К ней прибавляется шум, измеренный на заводских настройках.</summary>
    const double OffsetSlowdown = 0.05, PowerSlowdown = 0.03;
    /// <summary>При большем шуме замер скорости ни о чём не говорит.</summary>
    const double MaxNoise = 0.06;

    public event Action<TuneProgress>? Progress;
    public event Action<string>? PhaseChanged;
    public event Action<Telemetry>? Sampled;
    public event Action? StepsChanged;

    string _reference = "";
    double _noise;
    TimeSpan _left;

    AppState State => store.State;
    TuningJournal Journal => State.Tuning!;

    /// <summary>
    /// Возвращает профиль или null, если улучшить нечего. Железо остаётся на найденном значении.
    /// Журнал подбора закрывает вызывающий код одной записью вместе с профилем.
    /// </summary>
    public async Task<Profile?> RunAsync(TuneMode mode, OriginalState original, string fingerprint, CancellationToken ct)
    {
        State.Tuning = new TuningJournal
        {
            Mode = mode,
            Phase = mode == TuneMode.Offset ? TunePhase.Probe : TunePhase.Baseline,
            Settings = State.Settings.Sanitized(),
            Fingerprint = fingerprint,
        };
        State.History = Journal.Steps;
        State.HistoryMode = mode;
        store.Save();
        StepsChanged?.Invoke();
        _reference = "";
        _left = TunePlan.Max(Journal.Settings, mode);

        hw.Restore(original);
        if (mode == TuneMode.Offset)
        {
            Progress?.Invoke(new("Проверяю, снижается ли напряжение на самом деле", mode, 0, TimeSpan.Zero, _left));
            switch (VidProbe.Run(hw, original, ct))
            {
                case ProbeVerdict.Ignored:
                    throw new TuneException("Процессор принял команду, но напряжение не снизил. Так работает Undervolt Protection: из Windows это не обойти, нужна настройка в BIOS.");
                case ProbeVerdict.Inconclusive:
                    throw new TuneException("Не удалось подтвердить снижение напряжения. Закрой тяжёлые программы и повтори подбор.");
            }
            Journal.Phase = TunePhase.Baseline;
            store.Save();
        }

        // Два одинаковых прогона: их расхождение и есть шум замера, а заводская стабильность проверяется дважды.
        var baseline = await BaselineAsync("Стресс-тест стока, 1 из 2", ct);
        var repeat = await BaselineAsync("Стресс-тест стока, 2 из 2", ct);
        var (low, high) = (Math.Min(baseline.Score, repeat.Score), Math.Max(baseline.Score, repeat.Score));
        _noise = high > 0 ? 1 - low / high : 1;
        if (_noise > MaxNoise)
            throw new TuneException($"Два одинаковых замера разошлись на {_noise * 100:0.0}%: мешают другие программы. Закрой браузер, игры и загрузки, затем повтори подбор.");
        baseline.Score = (baseline.Score + repeat.Score) / 2;
        baseline.AvgPower = (baseline.AvgPower + repeat.AvgPower) / 2;
        baseline.MaxTemp = Math.Max(baseline.MaxTemp, repeat.MaxTemp);
        baseline.Throttled |= repeat.Throttled;
        Journal.Baseline = baseline;
        AddStep(baseline);

        _left -= TunePlan.Measure;
        var (before, benchError) = await MeasureAsync("Замер: сток", mode, 0, _left, () => true, ct);
        if (before is null) throw StockUnstable(benchError);
        Journal.Before = before;
        store.Save();

        return mode == TuneMode.Offset
            ? await TuneOffsetAsync(original, ct)
            : await TunePowerAsync(original, ct);
    }

    async Task<StepRecord> BaselineAsync(string title, CancellationToken ct)
    {
        var step = await TestAsync(title, 0, Journal.Settings.TestSeconds, () => true, ct);
        return step.Outcome != StepOutcome.Failed ? step : throw StockUnstable(step.Note);
    }

    public static TuneException StockUnstable(string error) =>
        new($"ПК нестабилен даже на стоке: {error}. Снижать напряжение нельзя. Обнови BIOS и проверь процессор и память.");

    async Task<Profile?> TuneOffsetAsync(OriginalState original, CancellationToken ct)
    {
        var s = Journal.Settings;
        var best = Journal.Baseline!.Score;
        var reason = $"Достигнут выбранный предел {Text.Mv(s.LimitMv)}";

        for (var mv = -s.StepMv; mv >= s.LimitMv; mv -= s.StepMv)
        {
            Begin(TunePhase.Testing, mv);
            hw.SetOffset(original, mv);
            var step = await TestOffsetAsync("Проверяю", original, mv, s.TestSeconds, ct);

            // Потеря скорости без перегрева — признак CEP: процессор растягивает такты.
            if (IsSlower(step, best))
            {
                step = await TestOffsetAsync("Перепроверяю скорость", original, mv, s.TestSeconds, ct);
                if (IsSlower(step, best))
                {
                    step.Outcome = StepOutcome.Slower;
                    step.Note = "Скорость упала без перегрева: похоже, сработала защита CEP";
                }
            }

            if (step.Outcome != StepOutcome.Ok)
            {
                hw.Restore(original); // сначала безопасное напряжение, потом запись на диск
                AddStep(step);
                reason = $"На {Text.Mv(mv)}: {step.Note}";
                break;
            }
            best = Math.Max(best, step.Score);
            Journal.LastStable = mv;
            AddStep(step);
        }

        // Контрольный тест вдвое дольше. Если значение его не выдержало, поднимаемся на шаг.
        for (var mv = Math.Min(0, Journal.LastStable + s.MarginMv); mv < 0; mv = Math.Min(0, mv + s.StepMv))
        {
            Begin(TunePhase.Confirm, mv);
            hw.SetOffset(original, mv);
            var result = await TestOffsetAsync("Контрольный тест", original, mv, s.TestSeconds * 2, ct);
            if (result.Outcome == StepOutcome.Ok)
            {
                var value = mv;
                var (after, error) = await MeasureAsync("Замер: итог", TuneMode.Offset, mv, TimeSpan.Zero, () => hw.VerifyOffset(original, value), ct);
                if (after is not null) return NewProfile(mv, reason, after);
                result.Outcome = StepOutcome.Failed; // ошибка в замере — та же нестабильность
                result.Note = error;
            }
            hw.Restore(original);
            AddStep(result);
            reason = $"Контрольный тест на {Text.Mv(mv)}: {result.Note}";
            Journal.LastStable = Math.Min(0, mv + s.StepMv);
            store.Save();
        }
        return null;
    }

    async Task<Profile?> TunePowerAsync(OriginalState original, CancellationToken ct)
    {
        var baseline = Journal.Baseline!;
        if (baseline.AvgPower < Limits.MinPowerW)
            throw new TuneException($"Под нагрузкой процессор потребляет {baseline.AvgPower:0} Вт, снижать лимит дальше незачем.");
        StepRecord? best = null;
        var reason = "Достигнут нижний предел подбора";
        foreach (var percent in TunePlan.PowerPercents)
        {
            var watts = (int)Math.Round(baseline.AvgPower * percent / 100);
            if (watts < Limits.MinPowerW) break;
            Begin(TunePhase.Testing, watts);
            hw.SetPowerLimit(original, watts);
            var step = await TestAsync("Проверяю", watts, Journal.Settings.TestSeconds, () => hw.VerifyPowerLimit(original, watts), ct);
            if (step.Outcome == StepOutcome.Ok && step.Score < baseline.Score * (1 - PowerSlowdown - _noise))
            {
                step.Outcome = StepOutcome.Slower;
                step.Note = $"скорость ниже на {(1 - step.Score / baseline.Score) * 100:0.0}%";
            }
            AddStep(step);
            if (step.Outcome == StepOutcome.Failed)
            {
                hw.Restore(original);
                throw new TuneException($"Ошибка при сниженной мощности: {step.Note}. Напряжение программа не меняла, значит, нестабилен сам ПК.");
            }
            if (step.Outcome == StepOutcome.Slower)
            {
                reason = $"На {watts} Вт {step.Note}";
                break;
            }
            best = step;
            Journal.LastStable = watts;
            store.Save();
        }
        if (best is null) return null;
        Begin(TunePhase.Testing, best.Value);
        hw.SetPowerLimit(original, best.Value);
        var (after, error) = await MeasureAsync("Замер: итог", TuneMode.Power, best.Value, TimeSpan.Zero, () => hw.VerifyPowerLimit(original, best.Value), ct);
        if (after is null)
            throw new TuneException($"Ошибка в итоговом замере: {error}. Напряжение программа не меняла, значит, нестабилен сам ПК.");
        return NewProfile(best.Value, reason, after);
    }

    Profile NewProfile(int value, string reason, Dictionary<string, Metric> after) => new()
    {
        Mode = Journal.Mode,
        Value = value,
        Confirmed = true,
        Fingerprint = Journal.Fingerprint,
        CreatedUtc = DateTime.UtcNow,
        Reason = reason,
        Before = Journal.Before,
        After = after,
    };

    /// <summary>Профиль из прерванного подбора: последнее стабильное значение, без контрольного теста.</summary>
    public static Profile? FromInterrupted(TuningJournal journal, string reason)
    {
        var s = journal.Settings;
        var value = journal.LastStable;
        if (journal.Mode == TuneMode.Offset)
        {
            // Сбой при контрольном тесте опровергает само значение, поэтому поднимаемся на шаг.
            value = journal.Phase == TunePhase.Confirm
                ? Math.Max(journal.Current + s.StepMv, value + s.MarginMv)
                : value + s.MarginMv;
            if (value >= 0) return null;
        }
        else if (value <= 0) return null;

        return new Profile
        {
            Mode = journal.Mode,
            Value = value,
            Fingerprint = journal.Fingerprint,
            CreatedUtc = DateTime.UtcNow,
            Reason = reason,
            Before = journal.Before,
        };
    }

    void Begin(TunePhase phase, int value)
    {
        Journal.Phase = phase;
        Journal.Current = value;
        store.Save(); // обязательно ДО записи в процессор
    }

    void AddStep(StepRecord step)
    {
        Journal.Steps.Add(step);
        store.Save();
        StepsChanged?.Invoke();
    }

    bool IsSlower(StepRecord step, double best) =>
        step.Outcome == StepOutcome.Ok && !step.Throttled && step.Score < best * (1 - OffsetSlowdown - _noise);

    Task<StepRecord> TestOffsetAsync(string title, OriginalState original, int mv, int seconds, CancellationToken ct) =>
        TestAsync(title, mv, seconds, () => hw.VerifyOffset(original, mv), ct);

    async Task<StepRecord> TestAsync(string title, int value, int seconds, Func<bool> verify, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // После контрольного теста остаётся только итоговый замер. Повторы для перепроверки скорости в план не входят.
        var planned = TimeSpan.FromSeconds(seconds);
        _left = Journal.Phase == TunePhase.Confirm || _left < planned ? TunePlan.Measure : _left - planned;
        Progress?.Invoke(new(title, Journal.Mode, value, planned, _left));
        var started = DateTime.UtcNow;
        var step = new StepRecord { Value = value };
        double powerSum = 0;
        int powerSamples = 0, fullLoadSamples = Math.Max(1, (int)(seconds * 0.35));

        var result = await LoadAsync(t => stress.RunAsync(seconds, _reference, p => PhaseChanged?.Invoke(p), t), t =>
        {
            step.MaxTemp = Math.Max(step.MaxTemp, t.TempC);
            step.Throttled |= t.Throttling;
            if (powerSamples >= fullLoadSamples) return; // мощность считаем по фазе полной нагрузки
            powerSum += t.PowerW;
            powerSamples++;
        }, ct);
        step.AvgPower = powerSamples > 0 ? powerSum / powerSamples : 0;
        step.Score = result.Score;
        if (!result.Ok)
        {
            step.Outcome = StepOutcome.Failed;
            step.Note = result.Error;
            return step;
        }
        if (_reference.Length == 0) _reference = result.Reference;

        if (await CheckAfterAsync(started, verify, ct) is { } whea)
        {
            step.Outcome = StepOutcome.Failed;
            step.Note = whea;
        }
        return step;
    }

    /// <summary>
    /// Полный замер для таблицы «было/стало». При ошибке вычислений, падении или WHEA возвращает причину.
    /// </summary>
    public async Task<(Dictionary<string, Metric>? Values, string Error)> MeasureAsync(
        string title, TuneMode mode, int value, TimeSpan after, Func<bool> verify, CancellationToken ct)
    {
        const int settleSamples = 3; // начало каждого теста: температура и мощность ещё не установились
        ct.ThrowIfCancellationRequested();
        Progress?.Invoke(new(title, mode, value, TunePlan.Measure, after, true));
        var started = DateTime.UtcNow;
        var runs = new Dictionary<string, List<double>>();
        void Add(string key, double x)
        {
            if (!runs.TryGetValue(key, out var list)) runs[key] = list = [];
            list.Add(x);
        }

        for (var run = 0; run < TunePlan.BenchRuns; run++)
        {
            var phase = "";
            var samples = new List<(string Phase, Telemetry Data)>();
            var result = await LoadAsync(t => stress.BenchmarkAsync(TunePlan.BenchSeconds, p =>
            {
                Volatile.Write(ref phase, p);
                PhaseChanged?.Invoke(p);
            }, t), t => samples.Add((Volatile.Read(ref phase), t)), ct);
            if (result.Error.Length > 0) return (null, result.Error);

            foreach (var (key, x) in result.Values) Add(key, x);
            foreach (var group in samples.Where(s => s.Phase.Length > 0).GroupBy(s => s.Phase, s => s.Data))
            {
                var settled = group.Skip(Math.Min(settleSamples, group.Count() / 2)).ToList();
                Add(BenchKeys.Power(group.Key), settled.Average(t => t.PowerW));
                Add(BenchKeys.Temp(group.Key), settled.Average(t => t.TempC));
            }
        }
        if (await CheckAfterAsync(started, verify, ct) is { } whea) return (null, whea);
        return (runs.Where(r => r.Value.Count == TunePlan.BenchRuns).ToDictionary(r => r.Key, r => Metric.From(r.Value)), "");
    }

    /// <summary>Выполняет нагрузку и раз в секунду снимает телеметрию.</summary>
    async Task<T> LoadAsync<T>(Func<CancellationToken, Task<T>> start, Action<Telemetry> onSample, CancellationToken ct)
    {
        hw.ReadTelemetry(); // обнуляет счётчик энергии
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = start(stop.Token);
        try
        {
            while (await Task.WhenAny(run, Task.Delay(1000, CancellationToken.None)) != run)
            {
                var t = hw.ReadTelemetry();
                Sampled?.Invoke(t);
                onSample(t);
            }
            var result = await run;
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            stop.Cancel(); // если сломалась телеметрия, тест не должен остаться без присмотра
            try { await run; } catch (Exception) { }
            throw;
        }
    }

    /// <summary>Аппаратная ошибка за время теста или null. Если настройки за это время сбились, бросает TuneException.</summary>
    async Task<string?> CheckAfterAsync(DateTime started, Func<bool> verify, CancellationToken ct)
    {
        await Task.Delay(settleMs, ct); // WHEA пишется в журнал с задержкой
        if (errors.ErrorsSince(started) is { } whea) return whea;
        // Если значение сбросил сон или другая программа, тест шёл на чужих настройках.
        return verify() ? null : throw new TuneException("Во время теста настройки процессора изменились: их сбросил сон или другая программа. Закрой MSI Center, XTU и ThrottleStop и попробуй снова.");
    }
}

public static class Text
{
    public static string Mv(int mv) => mv == 0 ? "0 мВ" : $"−{Math.Abs(mv)} мВ";
    public static string Value(TuneMode mode, int value) => mode == TuneMode.Offset ? Mv(value) : $"{value} Вт";
}
