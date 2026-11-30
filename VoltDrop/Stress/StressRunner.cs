using System.Diagnostics;
using System.Globalization;
using System.Text;
using VoltDrop.Core;
using VoltDrop.Hardware;

namespace VoltDrop.Stress;

/// <summary>Запускает тесты отдельным процессом. Падение, зависание и неполный вывод — это провал теста.</summary>
public sealed class StressRunner : IStress
{
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(12);

    public async Task<StressResult> RunAsync(int seconds, string reference, Action<string> onPhase, CancellationToken ct)
    {
        List<string> args = ["--stress", seconds.ToString(CultureInfo.InvariantCulture)];
        if (reference.Length > 0) args.Add(reference);
        double? score = null;
        var newReference = "";
        var error = await Execute("Стресс-тест", args, seconds, (key, value) =>
        {
            if (key == "PHASE") onPhase(value);
            else if (key == "REF") newReference = value;
            else if (key == "SCORE") score = Number(value);
        }, ct);
        if (error.Length == 0 && score is null) error = "Стресс-тест не вернул результат";
        return error.Length == 0
            ? new StressResult(true, "", score!.Value, newReference)
            : new StressResult(false, error, 0, "");
    }

    public async Task<BenchResult> BenchmarkAsync(int seconds, Action<string> onPhase, CancellationToken ct)
    {
        var values = new Dictionary<string, double>();
        var error = await Execute("Замер", ["--bench", seconds.ToString(CultureInfo.InvariantCulture)], seconds, (key, value) =>
        {
            if (key == "PHASE") onPhase(value);
            else if (key == "V" && value.Split(' ') is [var name, var number]) values[name] = Number(number);
        }, ct);
        return new BenchResult(error, values);
    }

    static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>Возвращает текст ошибки или пустую строку.</summary>
    static async Task<string> Execute(string name, List<string> args, int seconds, Action<string, string> onLine, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) info.ArgumentList.Add(a);

        using var process = Process.Start(info) ?? throw new TuneException($"{name}: процесс не запустился.");
        var error = "";
        var done = false;
        var total = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                string? line;
                try { line = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(Silence, ct); }
                catch (TimeoutException) { return $"{name}: процесс завис"; }
                if (line is null) break;
                var space = line.IndexOf(' ');
                if (line == "DONE") done = true;
                else if (line.StartsWith("ERR ")) error = line[4..];
                else if (space > 0) onLine(line[..space], line[(space + 1)..]);
                if (total.Elapsed.TotalSeconds > seconds * 1.5 + 30) return $"{name}: превышено время ожидания";
            }
            try { await process.WaitForExitAsync(ct).WaitAsync(Silence, ct); }
            catch (TimeoutException) { return $"{name}: процесс завис при завершении"; }

            return error.Length > 0 ? error
                : done && process.ExitCode == 0 ? ""
                : $"{name}: процесс аварийно завершился (код 0x{process.ExitCode:X})";
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }
}
