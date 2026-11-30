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
    volatile bool _resetAfterStop;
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
    /// <summary>Важное сообщение: в открытом окне оно уже есть в баннере.</summary>
    public event Action<string>? Notify;
    /// <summary>Короткое уведомление об успешном действии: показать и скрыть.</summary>
    public event Action<string>? Info;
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
            Info?.Invoke("Профиль в этот раз не включён, работает сток.");
            return;
        }
        Apply(profile);
        Info?.Invoke($"Включён профиль «{profile.Title}»");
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
                State.PausedReason = "Подбор оборвался без заметного снижения напряжения. Если ПК завис или перезагрузился, он нестабилен и на стоке.";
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
                    ? "После сбоя стабильного снижения не осталось, работает сток."
                    : $"После сбоя выбрано последнее стабильное значение: {Text.Mv(profile.Value)}.";
            }
        }
        else
        {
            if (State.Profile is { } p)
            {
                p.Crashes++;
                State.PausedReason = $"Прошлый сеанс с профилем «{p.Title}» оборвался аварийно. Сам он больше не включится, пока ты не включишь его вручную.";
            }
            else State.PausedReason = "Прошлый сеанс оборвался аварийно.";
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

    const string Outdated = "После подбора изменились процессор, BIOS, микрокод или настройки напряжения. Этот профиль больше небезопасен, подбор нужно повторить.";

    /// <summary>Профиль подобран для этого процессора, платы, BIOS и микрокода. Драйвер для проверки не нужен.</summary>
    public bool IsForThisMachine(Profile profile) => profile.Fingerprint.StartsWith(hw.MachineId + "|", StringComparison.Ordinal);

    /// <summary>Полная проверка: ещё и смещения напряжения, заданные в BIOS.</summary>
    void EnsureCompatible(Profile profile, OriginalState original)
    {
        if (profile.Fingerprint != Fingerprint(original)) throw new TuneException(Outdated);
    }

    void Apply(Profile profile)
    {
        var original = Original();
        if (profile.Fingerprint != Fingerprint(original))
        {
            profile.Enabled = false;
            State.PausedReason = Outdated;
            store.Save();
            throw new TuneException(Outdated);
        }

        EnterGuard();
        try { Write(original, profile); }
        catch
        {
            LeaveGuard(original);
            throw;
        }
        Applied = true;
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

    /// <summary>Включает профиль; без <paramref name="id"/> — выбранный. Перед переключением всегда возвращается сток.</summary>
    public Task ApplyAsync(string? id = null) => Exclusive(AppPhase.Busy, () =>
    {
        if (Find(id) is not { } profile) return;
        EnsureCompatible(profile, Original()); // до того, как выключим текущий профиль
        Switch(profile);
        Info?.Invoke($"Включён профиль «{profile.Title}»");
    });

    Profile? Find(string? id) => id is null ? State.Profile : State.Profiles.Find(p => p.Id == id);

    void Switch(Profile profile)
    {
        if (State.Profile is { } previous) previous.Enabled = false;
        if (Applied) LeaveGuard(Original());
        State.Profile = profile;
        State.PausedReason = null;
        profile.Enabled = true;
        try { Apply(profile); }
        catch
        {
            // Не получилось включить сейчас — сам при следующем запуске тоже не включится.
            profile.Enabled = false;
            store.Save();
            throw;
        }
    }

    /// <summary>Поднять напряжение профиля на 10 мВ и включить его.</summary>
    public Task SoftenAsync() => Exclusive(AppPhase.Busy, () =>
    {
        if (State.Profile is not { Mode: TuneMode.Offset } profile) return;
        EnsureCompatible(profile, Original());
        if (Applied) LeaveGuard(Original());
        profile.Value = Math.Min(0, profile.Value + 10);
        profile.Confirmed = false;
        profile.Crashes = 0;
        profile.After = null; // замер относился к прежнему значению
        profile.Reason = "Напряжение поднято вручную";
        if (profile.Value == 0)
        {
            State.Profile = null;
            State.Profiles.Remove(profile);
            State.PausedReason = null;
            store.Save();
            Info?.Invoke("Смягчать больше некуда: профиль удалён, работает сток.");
            return;
        }
        Switch(profile);
        Info?.Invoke($"Профиль смягчён до {Text.Mv(profile.Value)}");
    });

    /// <summary>Возвращает значения BIOS. Во время подбора или замера сначала останавливает их: сток вернётся сам.</summary>
    public Task ResetAsync()
    {
        if (Phase == AppPhase.Tuning)
        {
            _resetAfterStop = true;
            StopTuning();
            return Task.CompletedTask;
        }
        return Exclusive(AppPhase.Busy, () =>
        {
            if (State.Profile is { } profile) profile.Enabled = false;
            LeaveGuard(Original());
            State.PausedReason = null;
            store.Save();
            Info?.Invoke("Сток восстановлен. Сохранённые профили остались.");
        });
    }

    public Task RenameAsync(string id, string name) => Exclusive(AppPhase.Busy, () =>
    {
        if (Find(id) is not { } profile) return;
        name = name.Trim();
        profile.Name = name.Length > Profile.MaxName ? name[..Profile.MaxName] : name;
        store.Save();
    });

    public Task DeleteAsync(string id) => Exclusive(AppPhase.Busy, () =>
    {
        if (Find(id) is not { } profile) return;
        if (profile == State.Profile)
        {
            profile.Enabled = false;
            if (Applied) LeaveGuard(Original());
            State.Profile = null;
            State.PausedReason = null;
        }
        State.Profiles.Remove(profile);
        store.Save();
        Info?.Invoke($"Профиль «{profile.Title}» удалён");
    });

    Tuner NewTuner()
    {
        var tuner = new Tuner(hw, stress, errors, store, settleMs);
        tuner.Progress += p => Progress?.Invoke(p);
        tuner.PhaseChanged += p => TestPhase?.Invoke(p);
        tuner.Sampled += t => Sampled?.Invoke(t);
        tuner.StepsChanged += () => Changed?.Invoke();
        return tuner;
    }

    /// <summary>Заново меряет выбранный профиль для таблицы: сначала сток, потом профиль. Подбор не нужен.</summary>
    public Task MeasureAsync() => Exclusive(AppPhase.Tuning, async () =>
    {
        if (State.Profile is not { } profile) return;
        var original = Original();
        EnsureCompatible(profile, original);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        _tuning = cts;
        _resetAfterStop = false;
        var (wasApplied, wasEnabled) = (Applied, profile.Enabled);
        var tuner = NewTuner();
        try
        {
            // На время замера профиль выключен и на диске: если ПК упадёт, сам он не включится.
            profile.Enabled = false;
            LeaveGuard(original);
            var (before, stockError) = await tuner.MeasureAsync("Замер: сток", profile.Mode, 0, TunePlan.Measure, () => true, cts.Token);
            if (before is null) throw Tuner.StockUnstable(stockError);

            EnterGuard();
            Write(original, profile);
            var (after, error) = await tuner.MeasureAsync("Замер: профиль", profile.Mode, profile.Value, TimeSpan.Zero,
                () => profile.Mode == TuneMode.Offset ? hw.VerifyOffset(original, profile.Value) : hw.VerifyPowerLimit(original, profile.Value), cts.Token);
            if (after is null)
            {
                profile.Crashes++;
                profile.Confirmed = false;
                throw new TuneException($"Профиль «{profile.Title}» нестабилен: {error}. Он выключен, работает сток.");
            }

            profile.Before = before;
            profile.After = after;
            if (wasApplied) KeepApplied(profile);
            else
            {
                profile.Enabled = wasEnabled;
                LeaveGuard(original);
            }
            Info?.Invoke("Замер готов");
        }
        catch (OperationCanceledException)
        {
            LeaveGuard(original);
            if (!wasApplied || _shutDown || _resetAfterStop)
            {
                // При выходе профиль остаётся выбранным для следующего запуска, при сбросе — нет.
                profile.Enabled = wasEnabled && !_resetAfterStop;
                store.Save();
            }
            else Switch(profile);
            Info?.Invoke(_resetAfterStop ? "Замер остановлен, работает сток" : "Замер остановлен");
        }
        catch
        {
            LeaveGuard(original);
            throw;
        }
        finally { _tuning = null; }
    });

    void KeepApplied(Profile profile)
    {
        lock (_shutdownLock)
        {
            if (_shutDown) throw new OperationCanceledException();
            profile.Enabled = true;
            Applied = true;
            store.Save();
        }
    }
    public Task TuneAsync(TuneMode mode) => Exclusive(AppPhase.Tuning, async () =>
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        _tuning = cts;
        _resetAfterStop = false;
        var original = Original();
        if (Applied) LeaveGuard(original);
        var previous = State.Profile;
        if (previous is not null) previous.Enabled = false;
        State.PausedReason = null;

        var tuner = NewTuner();
        try
        {
            var profile = await tuner.RunAsync(mode, original, Fingerprint(original), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (profile is null)
            {
                hw.Restore(original);
                FinishTuning(null, false);
                Message = mode == TuneMode.Offset
                    ? "Запаса для снижения нет, работает сток."
                    : "Любой более низкий лимит заметно замедляет процессор. Работает сток.";
            }
            else
            {
                profile.Enabled = true;
                // Найденное значение уже в процессоре: профиль, страж и конец подбора пишем одной записью.
                FinishTuning(profile, true);
                Applied = true;
                Info?.Invoke($"Подбор завершён. Профиль «{profile.Title}» сохранён и включён");
            }
            if (Message.Length > 0) Notify?.Invoke(Message);
        }
        catch (OperationCanceledException)
        {
            hw.Restore(original);
            var partial = State.Tuning is { } j ? Tuner.FromInterrupted(j, "Подбор остановлен вручную") : null;
            FinishTuning(partial ?? previous, false);
            Info?.Invoke(partial is null
                ? "Подбор остановлен, работает сток"
                : $"Подбор остановлен. Профиль «{partial.Title}» сохранён, но не включён");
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
            if (phase != AppPhase.Starting) Message = ""; // прошлое сообщение больше не актуально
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
