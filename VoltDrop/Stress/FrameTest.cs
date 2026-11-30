using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace VoltDrop.Stress;

/// <summary>
/// Кадр игры, посчитанный процессором: физика в одном потоке, затем картинка на всех ядрах. Картинка остаётся
/// в памяти, на экран ничего не выводится, видеокарта не участвует. Сцена повторяется по кругу,
/// и физика в конце каждого круга должна совпасть с первым: так ловятся ошибки вычислений.
/// </summary>
public static class FrameTest
{
    const int Width = 960, Height = 540, BandHeight = 10, Bands = Height / BandHeight;
    const int Bodies = 8000, Grid = 16, CycleFrames = 120;
    const float Radius = 0.035f;

    static readonly float[] X = new float[Bodies], Y = new float[Bodies], Z = new float[Bodies];
    static readonly float[] Vx = new float[Bodies], Vy = new float[Bodies], Vz = new float[Bodies];
    static readonly float[] Sx = new float[Bodies], Sy = new float[Bodies], Sz = new float[Bodies], Sr = new float[Bodies];
    static readonly int[] CellStart = new int[Grid * Grid * Grid + 2], CellOf = new int[Bodies], Sorted = new int[Bodies];
    static readonly float[] Depth = new float[Width * Height];
    static readonly uint[] Pixels = new uint[Width * Height];

    // Свой пул вместо Parallel.For: на гибридных процессорах Windows переносит потоки между P- и E-ядрами,
    // и FPS от прогона к прогону менялся на треть. Здесь каждый поток закреплён за своим ядром.
    static readonly SemaphoreSlim Go = new(0);
    static int _nextBand = Bands, _bandsDone;
    static volatile bool _stop;

    /// <summary>Время каждого кадра в секундах или null, если физика дала другой результат.</summary>
    public static List<double>? Run(double seconds, double warmUp, int mainCpu, Action heartbeat)
    {
        List<double>? times = null;
        Exception? error = null;
        _stop = false;
        var workers = Enumerable.Range(0, Environment.ProcessorCount).Where(cpu => cpu != mainCpu).Select(cpu => new Thread(() =>
        {
            StressWorker.Pin(cpu);
            while (true)
            {
                Go.Wait();
                if (_stop) return;
                DrawBands();
            }
        }) { IsBackground = true }).ToArray();
        foreach (var w in workers) w.Start();

        var main = new Thread(() =>
        {
            try
            {
                StressWorker.Pin(mainCpu);
                times = Frames(seconds, warmUp, workers.Length, heartbeat);
            }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        main.Start();
        main.Join();

        _stop = true;
        Go.Release(workers.Length);
        foreach (var w in workers) w.Join();
        return error is null ? times : throw error;
    }

    /// <summary>Полосы разбирают все потоки: кто быстрее, тот берёт больше. Опоздавший просто не найдёт свободных.</summary>
    static void DrawBands()
    {
        int band;
        while ((band = Interlocked.Increment(ref _nextBand) - 1) < Bands)
        {
            DrawBand(band);
            Interlocked.Increment(ref _bandsDone);
        }
    }

    static List<double>? Frames(double seconds, double warmUp, int workers, Action heartbeat)
    {
        var times = new List<double>(100_000);
        ulong? expected = null;
        Reset();
        var frame = 0;
        var nextBeat = 0.0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var start = clock.Elapsed.TotalSeconds;
            Simulate();
            Project(frame * 0.01f);
            Volatile.Write(ref _bandsDone, 0);
            Volatile.Write(ref _nextBand, 0); // только когда кадр полностью готов к рисованию
            var wake = workers - Go.CurrentCount;
            if (wake > 0) Go.Release(wake); // Release(0) бросает исключение
            DrawBands();
            var wait = new SpinWait();
            while (Volatile.Read(ref _bandsDone) < Bands) wait.SpinOnce(-1);
            var end = clock.Elapsed.TotalSeconds;
            if (start >= seconds * warmUp) times.Add(end - start);

            if (++frame == CycleFrames)
            {
                var hash = Checksum();
                expected ??= hash;
                if (hash != expected) return null;
                Reset();
                frame = 0;
            }
            if (end < nextBeat) continue;
            heartbeat();
            nextBeat = end + 1;
        }
        return times;
    }

    static void Reset()
    {
        var seed = 0x9E3779B97F4A7C15UL;
        float Next()
        {
            seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17;
            return (seed >> 40) / (float)(1 << 24) * 2 - 1;
        }
        for (var i = 0; i < Bodies; i++)
        {
            (X[i], Y[i], Z[i]) = (Next(), Next(), Next());
            (Vx[i], Vy[i], Vz[i]) = (Next() * 0.01f, Next() * 0.01f, Next() * 0.01f);
        }
    }

    static int Cell(float v) => Math.Clamp((int)((v + 1) * (Grid / 2f)), 0, Grid - 1);

    /// <summary>Движение и столкновения шаров. Соседи ищутся по сетке, как в игровых движках.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void Simulate()
    {
        // Сортировка подсчётом. Сдвиг на две клетки: после раскладки CellStart[c]..CellStart[c + 1] — тела клетки c.
        Array.Clear(CellStart);
        for (var i = 0; i < Bodies; i++)
        {
            X[i] += Vx[i]; Y[i] += Vy[i]; Z[i] += Vz[i];
            if (MathF.Abs(X[i]) > 1) { X[i] = MathF.CopySign(1, X[i]); Vx[i] = -Vx[i]; }
            if (MathF.Abs(Y[i]) > 1) { Y[i] = MathF.CopySign(1, Y[i]); Vy[i] = -Vy[i]; }
            if (MathF.Abs(Z[i]) > 1) { Z[i] = MathF.CopySign(1, Z[i]); Vz[i] = -Vz[i]; }
            CellOf[i] = (Cell(X[i]) * Grid + Cell(Y[i])) * Grid + Cell(Z[i]);
            CellStart[CellOf[i] + 2]++;
        }
        for (var c = 2; c < CellStart.Length; c++) CellStart[c] += CellStart[c - 1];
        for (var i = 0; i < Bodies; i++) Sorted[CellStart[CellOf[i] + 1]++] = i;

        const float minDistance = Radius * 2;
        for (var i = 0; i < Bodies; i++)
        {
            int cx = Cell(X[i]), cy = Cell(Y[i]), cz = Cell(Z[i]);
            for (var gx = Math.Max(0, cx - 1); gx <= Math.Min(Grid - 1, cx + 1); gx++)
                for (var gy = Math.Max(0, cy - 1); gy <= Math.Min(Grid - 1, cy + 1); gy++)
                    for (var gz = Math.Max(0, cz - 1); gz <= Math.Min(Grid - 1, cz + 1); gz++)
                    {
                        var cell = (gx * Grid + gy) * Grid + gz;
                        for (var k = CellStart[cell]; k < CellStart[cell + 1]; k++)
                        {
                            var j = Sorted[k];
                            if (j <= i) continue;
                            float dx = X[j] - X[i], dy = Y[j] - Y[i], dz = Z[j] - Z[i];
                            var d2 = dx * dx + dy * dy + dz * dz;
                            if (d2 >= minDistance * minDistance || d2 < 1e-9f) continue;
                            var inverse = 1 / MathF.Sqrt(d2);
                            dx *= inverse; dy *= inverse; dz *= inverse;
                            // Упругий удар равных масс: шары обмениваются скоростью вдоль линии удара, если сближаются.
                            var speed = (Vx[j] - Vx[i]) * dx + (Vy[j] - Vy[i]) * dy + (Vz[j] - Vz[i]) * dz;
                            if (speed >= 0) continue;
                            Vx[i] += speed * dx; Vy[i] += speed * dy; Vz[i] += speed * dz;
                            Vx[j] -= speed * dx; Vy[j] -= speed * dy; Vz[j] -= speed * dz;
                        }
                    }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void Project(float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        for (var i = 0; i < Bodies; i++)
        {
            var depth = -X[i] * sin + Z[i] * cos + 3;
            var scale = Height / depth;
            Sx[i] = Width / 2f + (X[i] * cos + Z[i] * sin) * scale;
            Sy[i] = Height / 2f + Y[i] * scale;
            Sz[i] = depth;
            Sr[i] = Radius * scale;
        }
    }

    /// <summary>Полоса кадра: буфер глубины, рассеянный свет и блик в каждом пикселе.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void DrawBand(int band)
    {
        int top = band * BandHeight, bottom = top + BandHeight;
        Depth.AsSpan(top * Width, BandHeight * Width).Fill(float.MaxValue);
        Pixels.AsSpan(top * Width, BandHeight * Width).Clear();
        for (var i = 0; i < Bodies; i++)
        {
            float cx = Sx[i], cy = Sy[i], r = Sr[i];
            if (cy + r < top || cy - r >= bottom) continue;
            int y0 = Math.Max(top, (int)(cy - r)), y1 = Math.Min(bottom - 1, (int)(cy + r));
            int x0 = Math.Max(0, (int)(cx - r)), x1 = Math.Min(Width - 1, (int)(cx + r));
            var inverse = 1 / r;
            for (var y = y0; y <= y1; y++)
            {
                var ny = (y - cy) * inverse;
                for (var x = x0; x <= x1; x++)
                {
                    var nx = (x - cx) * inverse;
                    var rest = 1 - nx * nx - ny * ny;
                    if (rest <= 0) continue;
                    var nz = MathF.Sqrt(rest);
                    var depth = Sz[i] - nz * Radius;
                    var index = y * Width + x;
                    if (depth >= Depth[index]) continue;
                    Depth[index] = depth;
                    var light = MathF.Max(0.1f, nx * -0.5f + ny * -0.6f + nz * 0.62f);
                    var shine = light * light;
                    shine *= shine;
                    shine *= shine;
                    var value = (uint)MathF.Min(255, light * 170 + shine * 85);
                    Pixels[index] = value << 16 | value << 8 | value;
                }
            }
        }
    }

    static ulong Checksum()
    {
        var hash = 1469598103934665603UL;
        for (var i = 0; i < Bodies; i++)
        {
            hash = (hash ^ BitConverter.SingleToUInt32Bits(X[i])) * 1099511628211UL;
            hash = (hash ^ BitConverter.SingleToUInt32Bits(Vy[i])) * 1099511628211UL;
        }
        return hash;
    }
}

public static class FrameStats
{
    /// <summary>
    /// Средний FPS и «1% низкий»: FPS на границе 1% самых медленных кадров (99-й перцентиль).
    /// Среднее по этим кадрам портила бы одна случайная заминка Windows.
    /// </summary>
    public static (double Fps, double Low) Summarize(List<double> frameSeconds)
    {
        var sorted = frameSeconds.OrderDescending().ToList();
        var worst = Math.Max(1, sorted.Count / 100);
        return (sorted.Count / sorted.Sum(), 1 / sorted[worst - 1]);
    }
}
