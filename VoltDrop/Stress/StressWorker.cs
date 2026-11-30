using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VoltDrop.Stress;

/// <summary>
/// Дочерний процесс стресс-теста. Каждый блок вычислений детерминирован, и его результат сверяется
/// с эталоном, снятым на заводском напряжении: так ловятся и тихие ошибки, без падений.
/// Протокол stdout: PHASE имя | HB | SCORE число | REF эталон | ERR текст | DONE.
/// </summary>
public static class StressWorker
{
    static readonly object Out = new();
    static volatile bool _stop;
    static string? _error;
    static ulong _refFma, _refInt;
    static readonly object ScoreLock = new();
    static double _score;
    static long _warmUntil;

    public static int Run(string[] args)
    {
        var seconds = int.Parse(args[0], CultureInfo.InvariantCulture);
        var reference = args.Length > 1 ? args[1] : "";
        if (!Fma.IsSupported || !Avx2.IsSupported)
        {
            Say("ERR Процессор не поддерживает AVX2 и FMA, встроенный тест не запустится");
            return 2;
        }
        // Приоритет ниже обычного: интерфейс и система должны отвечать во время теста.
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;

        ExitWithParent();

        if (reference.Length > 0)
        {
            var parts = reference.Split('-');
            _refFma = Convert.ToUInt64(parts[0], 16);
            _refInt = Convert.ToUInt64(parts[1], 16);
        }
        else
        {
            // Эталон снимается на заводском напряжении; двойной расчёт отсекает случайную ошибку.
            _refFma = FmaBlock();
            _refInt = IntBlock(NewBuffer());
            if (_refFma != FmaBlock() || _refInt != IntBlock(NewBuffer())) _error = "Расчёт эталона дал разные результаты";
        }

        var score = 0.0;
        if (_error is null)
        {
            score = FullLoad("Все ядра, AVX2 и FMA", seconds * 0.35, FmaLoop);
            if (_error is null) FullLoad("Все ядра, сжатие и кэш", seconds * 0.30, MixedLoop);
            if (_error is null) SingleCore("Ядра по одному, высокие частоты", seconds * 0.20);
            if (_error is null) FullLoad("Резкие скачки нагрузки", seconds * 0.15, BurstLoop);
        }
        if (_error is not null)
        {
            Say("ERR " + _error);
            return 1;
        }
        Say($"REF {_refFma:X16}-{_refInt:X16}");
        Say("SCORE " + score.ToString("R", CultureInfo.InvariantCulture));
        Say("DONE");
        return 0;
    }

    /// <summary>Если родитель исчез, его конец stdin закроется: тест не останется работать сам по себе.</summary>
    internal static void ExitWithParent() => new Thread(() =>
    {
        try { while (Console.In.Read() >= 0) { } } catch (IOException) { }
        Environment.Exit(3);
    }) { IsBackground = true }.Start();

    internal static void Say(string line)
    {
        lock (Out)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    static void Fail(string error)
    {
        Interlocked.CompareExchange(ref _error, error, null);
        _stop = true;
    }

    /// <summary>Нагружает все логические ядра. Для фазы FMA возвращает скорость, см. <see cref="FmaLoop"/>.</summary>
    static double FullLoad(string phase, double seconds, Action<int> loop)
    {
        Say("PHASE " + phase);
        _stop = false;
        _score = 0;
        _warmUntil = Environment.TickCount64 + (long)(seconds * 250); // первая четверть — прогрев
        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(cpu => new Thread(() => Guarded(cpu, loop)) { IsBackground = true }).ToArray();
        var clock = Stopwatch.StartNew();
        foreach (var t in threads) t.Start();
        Wait(clock, seconds);
        _stop = true;
        foreach (var t in threads) t.Join();
        return _score;
    }

    static void SingleCore(string phase, double seconds)
    {
        Say("PHASE " + phase);
        _stop = false;
        var thread = new Thread(() => Guarded(0, _ =>
        {
            var buffer = NewBuffer();
            for (var cpu = 0; !_stop; cpu = (cpu + 1) % Environment.ProcessorCount)
            {
                Pin(cpu);
                var slice = Stopwatch.StartNew();
                while (!_stop && slice.ElapsedMilliseconds < 350)
                {
                    CheckInt(buffer, cpu);
                    CheckFma(cpu);
                }
                Thread.Sleep(25); // пауза, чтобы ядро ушло в простой и снова разогналось
            }
        })) { IsBackground = true };
        var clock = Stopwatch.StartNew();
        thread.Start();
        Wait(clock, seconds);
        _stop = true;
        thread.Join();
    }

    static void Wait(Stopwatch clock, double seconds)
    {
        while (!_stop && clock.Elapsed.TotalSeconds < seconds)
        {
            Say("HB");
            Thread.Sleep((int)Math.Clamp((seconds - clock.Elapsed.TotalSeconds) * 1000, 1, 1000));
        }
    }

    static void Guarded(int cpu, Action<int> loop)
    {
        try
        {
            Pin(cpu);
            loop(cpu);
        }
        catch (Exception e) { Fail($"Сбой потока на логическом ядре {cpu}: {e.GetType().Name}"); }
    }

    /// <summary>
    /// Скорость — блоки на такты TSC, которые поток реально получил, в сумме по всем потокам.
    /// Время, отнятое другими программами, не учитывается, а снижение частоты и растяжение тактов (CEP) видны.
    /// </summary>
    static void FmaLoop(int cpu)
    {
        while (!_stop && Environment.TickCount64 < _warmUntil) CheckFma(cpu);
        QueryThreadCycleTime(GetCurrentThread(), out var start);
        var blocks = 0L;
        while (!_stop)
        {
            CheckFma(cpu);
            blocks++;
        }
        QueryThreadCycleTime(GetCurrentThread(), out var end);
        if (end > start)
            lock (ScoreLock) _score += blocks * 1e9 / (end - start);
    }

    static void MixedLoop(int cpu)
    {
        var buffer = NewBuffer();
        var unpacked = new byte[buffer.Length];
        using var packed = new MemoryStream(buffer.Length * 2);
        while (!_stop)
        {
            CheckInt(buffer, cpu);
            packed.SetLength(0);
            using (var deflate = new DeflateStream(packed, CompressionLevel.Fastest, true)) deflate.Write(buffer);
            packed.Position = 0;
            using (var inflate = new DeflateStream(packed, CompressionMode.Decompress, true)) inflate.ReadExactly(unpacked);
            if (!unpacked.AsSpan().SequenceEqual(buffer)) Fail($"Распакованные данные не совпали с исходными, логическое ядро {cpu}");
        }
    }

    /// <summary>Все потоки нагружаются и замирают по общим часам, примерно восемь раз в секунду.</summary>
    static void BurstLoop(int cpu)
    {
        while (!_stop)
        {
            if (Environment.TickCount64 / 60 % 2 == 0) CheckFma(cpu);
            else Thread.Sleep(1);
        }
    }

    static void CheckFma(int cpu)
    {
        if (FmaBlock() != _refFma) Fail($"Ошибка вычислений AVX2, логическое ядро {cpu}");
    }

    static void CheckInt(byte[] buffer, int cpu)
    {
        if (IntBlock(buffer) != _refInt) Fail($"Ошибка целочисленных вычислений, логическое ядро {cpu}");
    }

    const int FmaIterations = 100_000;
    /// <summary>Операций в блоке: 10 векторов по 4 числа, в каждом умножение и сложение.</summary>
    internal const double FmaBlockFlops = FmaIterations * 10.0 * 4 * 2;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static ulong FmaBlock()
    {
        var mul = Vector256.Create(0.9999997);
        var add = Vector256.Create(0.0000013);
        var a0 = Vector256.Create(0.11, 0.12, 0.13, 0.14);
        var a1 = Vector256.Create(0.21, 0.22, 0.23, 0.24);
        var a2 = Vector256.Create(0.31, 0.32, 0.33, 0.34);
        var a3 = Vector256.Create(0.41, 0.42, 0.43, 0.44);
        var a4 = Vector256.Create(0.51, 0.52, 0.53, 0.54);
        var a5 = Vector256.Create(0.61, 0.62, 0.63, 0.64);
        var a6 = Vector256.Create(0.71, 0.72, 0.73, 0.74);
        var a7 = Vector256.Create(0.81, 0.82, 0.83, 0.84);
        var a8 = Vector256.Create(0.91, 0.92, 0.93, 0.94);
        var a9 = Vector256.Create(1.01, 1.02, 1.03, 1.04);
        for (var i = 0; i < FmaIterations; i++)
        {
            a0 = Fma.MultiplyAdd(a0, mul, add);
            a1 = Fma.MultiplyAdd(a1, mul, add);
            a2 = Fma.MultiplyAdd(a2, mul, add);
            a3 = Fma.MultiplyAdd(a3, mul, add);
            a4 = Fma.MultiplyAdd(a4, mul, add);
            a5 = Fma.MultiplyAdd(a5, mul, add);
            a6 = Fma.MultiplyAdd(a6, mul, add);
            a7 = Fma.MultiplyAdd(a7, mul, add);
            a8 = Fma.MultiplyAdd(a8, mul, add);
            a9 = Fma.MultiplyAdd(a9, mul, add);
        }
        var hash = 0UL;
        Fold(ref hash, a0); Fold(ref hash, a1); Fold(ref hash, a2); Fold(ref hash, a3); Fold(ref hash, a4);
        Fold(ref hash, a5); Fold(ref hash, a6); Fold(ref hash, a7); Fold(ref hash, a8); Fold(ref hash, a9);
        return hash;
    }

    static void Fold(ref ulong hash, Vector256<double> value)
    {
        var bits = value.AsUInt64();
        for (var i = 0; i < 4; i++) hash = (hash ^ bits.GetElement(i)) * 0x9E3779B97F4A7C15UL;
    }

    /// <summary>256 КБ данных, которые наполовину сжимаются: работают и кэш L2, и сжатие.</summary>
    static byte[] NewBuffer()
    {
        var buffer = new byte[256 * 1024];
        var x = 0x2545F4914F6CDD1DUL;
        for (var i = 0; i < buffer.Length; i++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;
            buffer[i] = (i & 64) == 0 ? (byte)x : (byte)(i >> 8);
        }
        return buffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static ulong IntBlock(byte[] buffer)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(buffer);
        ulong h = 0xCBF29CE484222325, g = 0x100000001B3;
        for (var pass = 0; pass < 4; pass++)
            for (var i = 0; i < words.Length; i++)
            {
                h = (h ^ words[i]) * 0x9E3779B97F4A7C15UL;
                h ^= h >> 29;
                g += words[(int)(h & (ulong)(words.Length - 1))] ^ h; // случайный доступ к кэшу
            }
        return h ^ g;
    }

    internal static void Pin(int cpu)
    {
        if (cpu < 64) SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << cpu);
    }

    [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);
}
