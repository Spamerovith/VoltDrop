using VoltDrop.Hardware;

namespace VoltDrop.Core;

public enum ProbeVerdict { Confirmed, Ignored, Inconclusive }

/// <summary>
/// Проверяет, что смещение действует физически. С Undervolt Protection процессор может принять запись
/// и вернуть её при чтении, но не снизить напряжение. Поэтому по схеме A-B-A-B сравниваем VID
/// на одинаковом множителе: чередование убирает влияние прогрева.
/// </summary>
public static class VidProbe
{
    public const int DeltaMv = -20;
    const int Rounds = 4, SampleMs = 400, MinSamples = 20;

    public static ProbeVerdict Run(IHardware hw, OriginalState original, CancellationToken ct)
    {
        List<VidSample> stock = [], lowered = [];
        try
        {
            for (var i = 0; i < Rounds; i++)
            {
                ct.ThrowIfCancellationRequested();
                hw.Restore(original);
                Thread.Sleep(30);
                stock.AddRange(hw.SampleVid(SampleMs));
                hw.SetOffset(original, DeltaMv);
                Thread.Sleep(30);
                lowered.AddRange(hw.SampleVid(SampleMs));
            }
        }
        finally { hw.Restore(original); }
        return Judge(stock, lowered);
    }

    public static ProbeVerdict Judge(IEnumerable<VidSample> stock, IEnumerable<VidSample> lowered)
    {
        var a = Group(stock);
        var b = Group(lowered);
        double weight = 0, sum = 0;
        foreach (var (ratio, volts) in a)
        {
            if (!b.TryGetValue(ratio, out var other)) continue;
            var w = Math.Min(volts.Count, other.Count);
            sum += (Median(volts) - Median(other)) * 1000 * w;
            weight += w;
        }
        if (weight == 0) return ProbeVerdict.Inconclusive;
        var drop = sum / weight;
        return drop >= -DeltaMv * 0.5 ? ProbeVerdict.Confirmed
            : drop <= -DeltaMv * 0.2 ? ProbeVerdict.Ignored
            : ProbeVerdict.Inconclusive;
    }

    static Dictionary<int, List<double>> Group(IEnumerable<VidSample> samples) => samples
        .Where(s => s.Volts is > 0.4 and < 2)
        .GroupBy(s => s.Ratio)
        .Where(g => g.Count() >= MinSamples)
        .ToDictionary(g => g.Key, g => g.Select(s => s.Volts).Order().ToList());

    static double Median(List<double> sorted) => sorted[sorted.Count / 2];
}
