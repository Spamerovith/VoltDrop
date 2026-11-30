using System.Text.Json.Serialization;

namespace VoltDrop.Core;

public enum TuneMode { Offset, Power }
public enum TunePhase { Probe, Baseline, Testing, Confirm }
public enum StepOutcome { Ok, Failed, Slower }

public static class Limits
{
    /// <summary>Самое глубокое снижение относительно BIOS, мВ.</summary>
    public const int MaxDropMv = -150;
    /// <summary>Самое глубокое абсолютное смещение с учётом смещения из BIOS, мВ.</summary>
    public const int MinAbsoluteMv = -200;
    public const int MinPowerW = 65;
    /// <summary>Столько программа ждёт после автозапуска, не обращаясь к железу.</summary>
    public static readonly TimeSpan AutostartDelay = TimeSpan.FromSeconds(60);
}

public sealed class TuneSettings
{
    public int StepMv { get; set; } = 10;
    public int LimitMv { get; set; } = -100;
    public int TestSeconds { get; set; } = 180;
    /// <summary>На сколько мВ поднять итог над последним стабильным значением.</summary>
    public int MarginMv { get; set; }

    public TuneSettings Sanitized() => new()
    {
        StepMv = Math.Clamp(StepMv, 5, 20),
        LimitMv = Math.Clamp(LimitMv, Limits.MaxDropMv, -10),
        TestSeconds = Math.Clamp(TestSeconds, 1, 3600),
        MarginMv = Math.Clamp(MarginMv, 0, 50),
    };
}

public sealed class StepRecord
{
    /// <summary>мВ для Offset, Вт для Power. 0 — заводское значение.</summary>
    public int Value { get; set; }
    public StepOutcome Outcome { get; set; }
    public double Score { get; set; }
    public int MaxTemp { get; set; }
    public double AvgPower { get; set; }
    public bool Throttled { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>Незавершённый подбор. Если он есть в файле при старте, прошлый сеанс оборвался.</summary>
public sealed class TuningJournal
{
    public TuneMode Mode { get; set; }
    public TunePhase Phase { get; set; }
    /// <summary>Значение, которое проверяется прямо сейчас.</summary>
    public int Current { get; set; }
    public int LastStable { get; set; }
    public TuneSettings Settings { get; set; } = new();
    public StepRecord? Baseline { get; set; }
    /// <summary>Замер на стоке для таблицы «было/стало».</summary>
    public Dictionary<string, Metric>? Before { get; set; }
    public List<StepRecord> Steps { get; set; } = [];
    public string Fingerprint { get; set; } = "";
}

public sealed class Profile
{
    public const int MaxName = 40;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Имя от пользователя. Если оно пустое, показываем режим и значение.</summary>
    public string Name { get; set; } = "";
    public TuneMode Mode { get; set; }
    public int Value { get; set; }
    /// <summary>Значение прошло контрольный тест.</summary>
    public bool Confirmed { get; set; }
    /// <summary>Пользователь хочет, чтобы профиль действовал.</summary>
    public bool Enabled { get; set; }
    /// <summary>Железо, BIOS и микрокод, для которых подобран профиль.</summary>
    public string Fingerprint { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Сколько раз сеанс с этим профилем оборвался аварийно.</summary>
    public int Crashes { get; set; }
    /// <summary>Одинаковые замеры на стоке и с профилем, ключи — в <see cref="BenchKeys"/>.</summary>
    public Dictionary<string, Metric>? Before { get; set; }
    public Dictionary<string, Metric>? After { get; set; }

    [JsonIgnore]
    public string Title => Name.Length > 0 ? Name
        : $"{(Mode == TuneMode.Offset ? "Напряжение" : "Мощность")} {Text.Value(Mode, Value)}";
}

/// <summary>Значения BIOS. Снимаются один раз за загрузку Windows, до первой записи.</summary>
public sealed class OriginalState
{
    public uint BootId { get; set; }
    /// <summary>Домен OC Mailbox → исходное слово данных.</summary>
    public Dictionary<int, uint> Domains { get; set; } = [];
    public ulong PowerLimit { get; set; }
}

public sealed class AppState
{
    public TuneSettings Settings { get; set; } = new();
    /// <summary>Самому проверять, вышла ли новая версия. Ставится она только с согласия пользователя.</summary>
    public bool CheckUpdates { get; set; } = true;
    public TuningJournal? Tuning { get; set; }
    public List<Profile> Profiles { get; set; } = [];
    public string? SelectedId { get; set; }

    /// <summary>
    /// Выбранный профиль: только он может быть включён. Новый профиль при выборе добавляется в список,
    /// а null лишь снимает выбор и ничего не удаляет.
    /// </summary>
    [JsonIgnore]
    public Profile? Profile
    {
        get => Profiles.Find(p => p.Id == SelectedId);
        set
        {
            if (value is not null && !Profiles.Contains(value)) Profiles.Add(value);
            SelectedId = value?.Id;
        }
    }

    /// <summary>Единственный профиль из версий до 1.2. При загрузке переезжает в общий список.</summary>
    [JsonPropertyName("Profile"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Profile? LegacyProfile { get; set; }

    /// <summary>Страж: true, пока в процессоре стоит профиль. Попадает на диск ДО записи в MSR.</summary>
    public bool GuardActive { get; set; }
    /// <summary>Почему автоприменение остановлено. Снимается только вручную.</summary>
    public string? PausedReason { get; set; }
    public OriginalState? Original { get; set; }
    public TuneMode HistoryMode { get; set; }
    public List<StepRecord> History { get; set; } = [];
}

public readonly record struct VidSample(int Ratio, double Volts);

public sealed record Telemetry(int TempC, int TjMax, double PowerW, double Vid, int Ratio, bool Throttling);

/// <param name="Error">Пусто, если замер прошёл.</param>
public sealed record BenchResult(string Error, Dictionary<string, double> Values);

public sealed record StressResult(bool Ok, string Error, double Score, string Reference);

/// <summary>Ошибка с текстом, который можно показать пользователю.</summary>
public sealed class TuneException(string message) : Exception(message);
