using System.Diagnostics;
using System.Globalization;
using System.Text;
using VoltDrop.Core;
using VoltDrop.Hardware;

namespace VoltDrop.Stress;

/// <summary>Запускает тест отдельным процессом. Падение, зависание и неполный вывод — это провал теста.</summary>
public sealed class StressRunner : IStress
{
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(12);

    public async Task<StressResult> RunAsync(int seconds, string reference, Action<string> onPhase, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("--stress");
        info.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        if (reference.Length > 0) info.ArgumentList.Add(reference);

        using var process = Process.Start(info) ?? throw new TuneException("Не удалось запустить стресс-тест.");
        double? score = null;
        string error = "", newReference = "";
        var done = false;
        var total = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                string? line;
                try { line = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(Silence, ct); }
                catch (TimeoutException) { return Failed("Стресс-тест завис"); }
                if (line is null) break;
                if (line.StartsWith("PHASE ")) onPhase(line[6..]);
                else if (line.StartsWith("ERR ")) error = line[4..];
                else if (line.StartsWith("REF ")) newReference = line[4..];
                else if (line.StartsWith("SCORE ")) score = double.Parse(line[6..], CultureInfo.InvariantCulture);
                else if (line == "DONE") done = true;
                if (total.Elapsed.TotalSeconds > seconds * 1.5 + 30) return Failed("Стресс-тест не уложился в отведённое время");
            }
            try { await process.WaitForExitAsync(ct).WaitAsync(Silence, ct); }
            catch (TimeoutException) { return Failed("Стресс-тест завис при завершении"); }

            if (error.Length > 0) return Failed(error);
            if (!done || score is null || process.ExitCode != 0) return Failed($"Стресс-тест аварийно завершился (код 0x{process.ExitCode:X})");
            return new StressResult(true, "", score.Value, newReference);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    static StressResult Failed(string error) => new(false, error, 0, "");
}
