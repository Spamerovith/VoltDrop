namespace VoltDrop.Core;

/// <summary>Среднее по прогонам и их относительное расхождение: это погрешность замера.</summary>
public sealed record Metric(double Value, double Spread)
{
    public static Metric From(IReadOnlyCollection<double> runs) =>
        new(runs.Average(), runs.Min() > 0 ? runs.Max() / runs.Min() - 1 : 0);
}

/// <summary>Названия тестов замера и ключи результатов. Расход и температура снимаются отдельно в каждом тесте.</summary>
public static class BenchKeys
{
    public const string Game = "Игровой кадр", Archive = "Архивация, все ядра", Single = "Один поток", Max = "Максимальная нагрузка";
    public const string Fps = "fps", LowFps = "lowFps", ArchiveSpeed = "archive", SingleSpeed = "single", Gflops = "gflops";

    public static string Power(string phase) => phase + "|power";
    public static string Temp(string phase) => phase + "|temp";
}

public enum Trend { Same, Better, Worse }

public sealed record ReportRow(string Section, string Name, string Before, string After, string Change, Trend Trend);

/// <summary>Таблица «сток/профиль». Разница в пределах погрешности не считается ни плюсом, ни минусом.</summary>
public static class Report
{
    public const string Note =
        "FPS считает процессор без видеокарты. В играх он другой, а если игра упирается в видеокарту, почти не изменится.";
    const string WithinNoise = "в пределах погрешности";
    /// <summary>Меньшую разницу не засчитываем, даже если прогоны случайно совпали.</summary>
    const double MinNoise = 0.01, MinTempNoise = 2;

    public static List<ReportRow> Build(Profile? profile)
    {
        var rows = new List<ReportRow>();
        if (profile is not { Before: { } before, After: { } after }) return rows;

        void Add(string section, string name, string key, string format, bool higherIsBetter)
        {
            if (before.TryGetValue(key, out var a) && after.TryGetValue(key, out var b) && a.Value > 0 && b.Value > 0)
                rows.Add(Relative(section, name, a, b, format, higherIsBetter));
        }
        void AddTemp(string section)
        {
            if (before.TryGetValue(BenchKeys.Temp(section), out var a) && after.TryGetValue(BenchKeys.Temp(section), out var b))
                rows.Add(Temperature(section, a, b));
        }

        Add(BenchKeys.Game, "Средний FPS", BenchKeys.Fps, "0", true);
        Add(BenchKeys.Game, "1% низкий FPS", BenchKeys.LowFps, "0", true);
        Add(BenchKeys.Game, "Расход процессора", BenchKeys.Power(BenchKeys.Game), "0 Вт", false);
        if (PerWatt(before) is { } perWattBefore && PerWatt(after) is { } perWattAfter)
            rows.Add(Relative(BenchKeys.Game, "FPS на ватт", perWattBefore, perWattAfter, "0.00", true));
        AddTemp(BenchKeys.Game);

        Add(BenchKeys.Archive, "Скорость", BenchKeys.ArchiveSpeed, "0 МБ/с", true);
        Add(BenchKeys.Archive, "Расход процессора", BenchKeys.Power(BenchKeys.Archive), "0 Вт", false);
        AddTemp(BenchKeys.Archive);

        Add(BenchKeys.Single, "Скорость", BenchKeys.SingleSpeed, "0.0 МБ/с", true);

        Add(BenchKeys.Max, "Скорость", BenchKeys.Gflops, "0 GFLOPS", true);
        Add(BenchKeys.Max, "Расход процессора", BenchKeys.Power(BenchKeys.Max), "0 Вт", false);
        AddTemp(BenchKeys.Max);
        return rows;
    }

    static Metric? PerWatt(Dictionary<string, Metric> m) =>
        m.TryGetValue(BenchKeys.Fps, out var fps) && m.TryGetValue(BenchKeys.Power(BenchKeys.Game), out var power) && power.Value > 0
            ? new Metric(fps.Value / power.Value, fps.Spread + power.Spread)
            : null;

    static ReportRow Relative(string section, string name, Metric a, Metric b, string format, bool higherIsBetter)
    {
        var change = b.Value / a.Value - 1;
        var same = Math.Abs(change) <= Math.Max(MinNoise, Math.Max(a.Spread, b.Spread));
        return new ReportRow(section, name, a.Value.ToString(format), b.Value.ToString(format),
            same ? WithinNoise : $"{change * 100:+0.0;−0.0}%",
            same ? Trend.Same : change > 0 == higherIsBetter ? Trend.Better : Trend.Worse);
    }

    static ReportRow Temperature(string section, Metric a, Metric b)
    {
        var change = b.Value - a.Value;
        var same = Math.Abs(change) <= Math.Max(MinTempNoise, Math.Max(a.Spread * a.Value, b.Spread * b.Value));
        return new ReportRow(section, "Температура", $"{a.Value:0} °C", $"{b.Value:0} °C",
            same ? WithinNoise : $"{change:+0;−0} °C",
            same ? Trend.Same : change < 0 ? Trend.Better : Trend.Worse);
    }

    /// <summary>Таблица текстом, чтобы ею можно было поделиться.</summary>
    public static string ToText(Profile profile, string system)
    {
        var lines = new List<string> { $"VoltDrop · {profile.Title}", system, "Сток → профиль" };
        foreach (var group in Build(profile).GroupBy(r => r.Section))
        {
            lines.Add("");
            lines.Add(group.Key);
            lines.AddRange(group.Select(r => $"  {r.Name}: {r.Before} → {r.After} ({r.Change})"));
        }
        lines.AddRange(["", Note]);
        return string.Join(Environment.NewLine, lines);
    }
}
