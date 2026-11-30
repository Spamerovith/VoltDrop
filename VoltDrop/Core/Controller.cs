using VoltDrop.Hardware;

namespace VoltDrop.Core;

public enum AppPhase { Waiting, Starting, Idle, Busy, Tuning }

/// <summary>
/// Решает, когда программе можно трогать железо.
///  • Автозапуск: минута ожидания, за которую драйвер даже не открывается. Ручной запуск: без ожидания.
///  • Страж записан на диск всё время, пока действует профиль. Снимается только после возврата
///    заводских значений. Если страж найден при старте, прошлый сеанс оборвался: профиль сам не применяется.
/// </summary>
public sealed class Controller(IHardware hw, IStress stress, IErrorMonitor errors, StateStore store, TimeSpan startDelay, int settleMs = 1500)
{
    readonly TimeSpan _startDelay = startDelay;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly CancellationTokenSource _quit = new();
    readonly TaskCompletionSource _skipWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object _shutdownLock = new();
    CancellationTokenSource? _tuning;
    bool _applyOnStart = true;
    bool _initialized;
    volatile bool _shutDown;
    int _resumeVersion;

    public AppPhase Phase { get; private set; } = startDelay > TimeSpan.Zero ? AppPhase.Waiting : AppPhase.Starting;
    public TimeSpan WaitLeft { get; private set; } = startDelay;
    public string? DriverError { get; private set; }
    public string Message { get; private set; } = "";
    public bool Applied { get; private set; }
    public AppState State => store.State;
    public bool Ready => _initialized && DriverError is null;
    public string? OffsetBlocked => hw.OffsetBlocked;
    public string? PowerBlocked => hw.PowerBlocked;

    public event Action? Changed;
    public event Action<string>? Notify;
    public event Action<TuneProgress>? Progress;
    public event Action<string>? TestPhase;
    public event Action<Telemetry>? Sampled;

    /// <summary>Отсчёт после автозапуска, затем единственная точка первого обращения к железу.</summary>
    public async Task StartAsync()
    {
        var until = Environment.TickCount64 + (long)_startDelay.TotalMilliseconds;
        while (!_quit.IsCancellationRequested && !_skipWait.Task.IsCompleted)
        {
            var left = until - Environment.TickCount64;
            if (left <= 0) break;
            WaitLeft = TimeSpan.FromMilliseconds(left);
            Changed?.Invoke();
            await Task.WhenAny(Task.Delay((int)Math.Min(left, 500), CancellationToken.None), _skipWait.Task).ConfigureAwait(false);
        }
        if (_quit.IsCancellationRequested) return;

        WaitLeft = TimeSpan.Zero;
        await Exclusive(AppPhase.Starting, Initialize);
    }

    /// <summary>Прервать ожидание по решению пользователя: сразу применить профиль или пропустить его.</summary>
    public void FinishWaiting(bool apply)
    {
        if (Phase != AppPhase.Waiting) return;
        _applyOnStart = apply;
        _skipWait.TrySetResult();
    }

    void Initialize()
    {
        // Разбираем следы прошлого сеанса ещё до открытия драйвера.
        var recovered = RecoverState();
        _initialized = true;
        DriverError = hw.Open();
        if (DriverError is not null) return;

        // После падения программы без перезагрузки в процессоре могло остаться наше значение.
        if (recovered && State.Original?.BootId == hw.BootId) hw.Restore(State.Original);

        if (State.Profile is not { Enabled: true } profile || State.PausedReason is not null) return;
        if (!_applyOnStart)
        {
            Message = "Профиль в этот раз не применён.";
            return;
        }
        Apply(profile);
        Notify?.Invoke($"Профиль {Text.Value(profile.Mode, profile.Value)} применён.");
    }

    /// <summary>true, если прошлый сеанс оборвался.</summary>
    bool RecoverState()
    {
        var journal = State.Tuning;
        var guard = State.GuardActive;
        if (journal is null && !guard) return false;

        if (journal is not null)
        {
            State.History = journal.Steps;
            State.HistoryMode = journal.Mode;
            State.Tuning = null;
            if (journal.Phase is TunePhase.Probe or TunePhase.Baseline || journal.Mode == TuneMode.Power)
            {
                State.PausedReason = "Подбор оборвался без заметного снижения напряжения. Если ПК завис или перезагрузился, он нестабилен и на заводских настройках.";
                if (State.Profile is not null) State.Profile.Enabled = false;
            }
            else
            {
                journal.Steps.Add(new StepRecord
                {
                    Value = journal.Current,
                    Outcome = StepOutcome.Failed,
                    Note = "ПК завис или перезагрузился",
                });
                var profile = Tuner.FromInterrupted(journal, $"На {Text.Mv(journal.Current)} ПК завис или перезагрузился");
                if (profile is not null) profile.Enabled = true;
                State.Profile = profile;
                State.PausedReason = null;
                Message = profile is null
                    ? "После сбоя стабильного снижения не осталось, работают заводские значения."
                    : $"После сбоя выбрано последнее стабильное значение: {Text.Mv(profile.Value)}.";
            }
        }
        else
        {
            State.PausedReason = State.Profile is { } p
                ? $"Прошлый сеанс с профилем {Text.Value(p.Mode, p.Value)} оборвался аварийно. Сам профиль больше не включится, пока ты не применишь его вручную."
                : "Прошлый сеанс оборвался аварийно.";
        }

        State.GuardActive = false;
        store.Save(); // итог разбора на диске до любых обращений к железу
        Notify?.Invoke(State.PausedReason ?? Message);
        return true;
    }

    /// <summary>Исходные значения BIOS. Второй раз за загрузку не снимаем: там уже может стоять наш профиль.</summary>
    OriginalState Original()
    {
        if (State.Original is { } saved && saved.BootId == hw.BootId) return saved;
        State.Original = hw.ReadOriginal();
        store.Save();
        return State.Original;
    }

    string Fingerprint(OriginalState original)
    {
        string Offset(int domain) => original.Domains.TryGetValue(domain, out var d) ? OcMailbox.GetOffsetRaw(d).ToString() : "-";
        return $"{hw.MachineId}|{Offset(OcMailbox.Core)}|{Offset(OcMailbox.Ring)}";
    }

    void Apply(Profile profile)
    {
        var original = Original();
        if (profile.Fingerprint != Fingerprint(original))
        {
            profile.Enabled = false;
            State.PausedReason = "После подбора изменились процессор, BIOS, микрокод или настройки напряжения. Старый профиль небезопасен, подбор нужно повторить.";
            store.Save();
            throw new TuneException(State.PausedReason);
        }

        EnterGuard();
        try { Write(original, profile); }
        catch
        {
            LeaveGuard(original);
            throw;
        }
        Applied = true;
        Message = "";
    }

    void Write(OriginalState original, Profile profile)
    {
        if (profile.Mode == TuneMode.Offset) hw.SetOffset(original, profile.Value);
        else hw.SetPowerLimit(original, profile.Value);
    }

    void EnterGuard()
    {
        lock (_shutdownLock)
        {
            if (_shutDown) throw new OperationCanceledException();
            State.GuardActive = true;
            store.Save();
        }
    }

    /// <summary>Страж снимается только после успешного возврата заводских значений.</summary>
    void LeaveGuard(OriginalState original)
    {
        hw.Restore(original);
        Applied = false;
        State.GuardActive = false;
        store.Save();
    }

    public Task ApplyAsync() => Exclusive(AppPhase.Busy, () =>
    {
        if (State.Profile is not { } profile) return;
        State.PausedReason = null;
        profile.Enabled = true;
        Apply(profile);
    });

    /// <summary>Поднять напряжение профиля на 10 мВ и применить его.</summary>
    public Task SoftenAsync() => Exclusive(AppPhase.Busy, () =>
    {
        if (State.Profile is not { Mode: TuneMode.Offset } profile) return;
        if (Applied) LeaveGuard(Original());
        profile.Value = Math.Min(0, profile.Value + 10);
        profile.Confirmed = false;
        State.PausedReason = null;
        if (profile.Value == 0)
        {
            State.Profile = null;
            store.Save();
            Message = "Снижать больше нечего, работают заводские значения.";
            return;
        }
        profile.Enabled = true;
        Apply(profile);
    });

    public Task ResetAsync() => Exclusive(AppPhase.Busy, () =>
    {
        if (State.Profile is { } profile) profile.Enabled = false;
        LeaveGuard(Original());
        Message = "Работают заводские значения.";
    });

    public Task TuneAsync(TuneMode mode) => Exclusive(AppPhase.Tuning, async () =>
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        _tuning = cts;
        var original = Original();
        Message = "";
        if (Applied) LeaveGuard(original);
        var previous = State.Profile;
        if (previous is not null) previous.Enabled = false;
        State.PausedReason = null;

        var tuner = new Tuner(hw, stress, errors, store, settleMs);
        tuner.Progress += p => Progress?.Invoke(p);
        tuner.PhaseChanged += p => TestPhase?.Invoke(p);
        tuner.Sampled += t => Sampled?.Invoke(t);
        tuner.StepsChanged += () => Changed?.Invoke();
        try
        {
            var profile = await tuner.RunAsync(mode, original, Fingerprint(original), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (profile is null)
            {
                hw.Restore(original);
                FinishTuning(null, false);
                Message = mode == TuneMode.Offset
                    ? "Запаса для снижения нет: работают заводские значения."
                    : "Любой более низкий лимит заметно замедляет процессор. Работают заводские значения.";
            }
            else
            {
                profile.Enabled = true;
                // Найденное значение уже в процессоре: профиль, страж и конец подбора пишем одной записью.
                FinishTuning(profile, true);
                Applied = true;
                Notify?.Invoke($"Подбор завершён. Профиль {Text.Value(profile.Mode, profile.Value)} применён.");
            }
            if (Message.Length > 0) Notify?.Invoke(Message);
        }
        catch (OperationCanceledException)
        {
            hw.Restore(original);
            var partial = State.Tuning is { } j ? Tuner.FromInterrupted(j, "Подбор остановлен вручную") : null;
            FinishTuning(partial ?? previous, false);
            Message = partial is null
                ? "Подбор остановлен."
                : $"Подбор остановлен. Последнее стабильное значение, {Text.Value(partial.Mode, partial.Value)}, сохранено, но не применено.";
        }
        catch
        {
            // Если вернуть значения не выйдет, журнал останется на диске и сработает при следующем старте.
            hw.Restore(original);
            FinishTuning(previous, false);
            throw;
        }
        finally { _tuning = null; }
    });

    void FinishTuning(Profile? profile, bool guard)
    {
        lock (_shutdownLock)
        {
            if (guard && _shutDown) throw new OperationCanceledException();
            State.Profile = profile;
            State.GuardActive = guard;
            State.Tuning = null;
            store.Save();
        }
    }

    public void StopTuning()
    {
        try { _tuning?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Сон сбрасывает значения. После пробуждения ждём столько же, сколько после автозапуска.</summary>
    public async Task OnResumeAsync(TimeSpan delay)
    {
        if (Phase == AppPhase.Tuning)
        {
            StopTuning();
            return;
        }
        if (!Applied) return;
        var version = ++_resumeVersion;
        try { await Task.Delay(delay, _quit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (version != _resumeVersion) return;
        await Exclusive(AppPhase.Busy, () =>
        {
            if (Applied && State.Profile is { Enabled: true } profile) Apply(profile);
        });
    }

    public void SaveSettings()
    {
        // Пока идёт ожидание или запуск, состояние прошлого сеанса ещё не разобрано.
        if (_initialized) store.Save();
    }

    public Telemetry? TryReadTelemetry()
    {
        if (!Ready || Phase != AppPhase.Idle) return null;
        try { return hw.ReadTelemetry(); }
        catch (TuneException) { return null; }
    }

    /// <summary>
    /// Штатный выход или выключение Windows. Возвращаем заводские значения и только потом снимаем стража.
    /// Если программа вышла ещё до разбора прошлого сеанса, его следы остаются нетронутыми.
    /// </summary>
    public void Shutdown()
    {
        lock (_shutdownLock)
        {
            if (_shutDown) return;
            _shutDown = true;
        }
        _quit.Cancel();
        // Прерванный подбор сам вернёт значения и закроет журнал. Windows ждёт программу около 5 секунд.
        if (!_gate.Wait(TimeSpan.FromSeconds(4))) return;
        try
        {
            if (Ready && Applied && State.Original is { } original) LeaveGuard(original);
            hw.Dispose();
        }
        catch (Exception e) when (e is TuneException or IOException) { }
        // Семафор не отпускаем: после выхода к железу больше никто не обратится.
    }

    Task Exclusive(AppPhase phase, Action action) => Exclusive(phase, () =>
    {
        action();
        return Task.CompletedTask;
    });

    async Task Exclusive(AppPhase phase, Func<Task> action)
    {
        if (phase != AppPhase.Starting && !Ready) return;
        if (!await _gate.WaitAsync(phase == AppPhase.Starting ? Timeout.Infinite : 0).ConfigureAwait(false)) return;
        try
        {
            if (_shutDown) return;
            Phase = phase;
            Changed?.Invoke();
            // Без возврата в UI-поток: при выходе он ждёт этот семафор в Shutdown.
            await Task.Run(action).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Message = e.Message;
            Notify?.Invoke(e.Message);
        }
        finally
        {
            Phase = AppPhase.Idle;
            _gate.Release();
            Changed?.Invoke();
        }
    }
}
