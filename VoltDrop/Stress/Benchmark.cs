using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Intrinsics.X86;
using VoltDrop.Core;

namespace VoltDrop.Stress;

/// <summary>
/// Дочерний процесс замера «было/стало». Набор тестов и их длительность всегда одинаковы.
/// Результаты каждого теста сверяются между собой: ошибка вычислений проваливает замер.
/// Вывод: PHASE имя | HB | V ключ число | ERR текст | DONE.
/// </summary>
public static class Benchmark
{
    /// <summary>Первая часть каждого теста — разогрев, в результат он не входит.</summary>
    const double WarmUp = 0.2;
    const int ChunkSize = 512 * 1024;

    static volatile bool _stop;
    static string? _error;
    static byte[] _file = [];
    static ulong _fma;

    public static int Run(string[] args)
    {
        var seconds = int.Parse(args[0], CultureInfo.InvariantCulture);
        if (!Fma.IsSupported || !Avx2.IsSupported)
        {
            StressWorker.Say("ERR Процессор не поддерживает AVX2 и FMA");
            return 2;
        }
        StressWorker.ExitWithParent();
        _file = LoadFile();
        _fma = StressWorker.FmaBlock();
        var cpus = Enumerable.Range(0, Environment.ProcessorCount).ToArray();
        // Всегда одно и то же ядро, но не нулевое: на нём работают прерывания Windows. На гибридных CPU это P-ядро.
        var mainCpu = Math.Min(2, cpus.Length - 1);

        Phase(BenchKeys.Game, () =>
        {
            if (FrameTest.Run(seconds * 0.34, WarmUp, mainCpu, Heartbeat) is not { } times)
            {
                Fail("Ошибка вычислений в тесте игрового кадра");
                return;
            }
            if (times.Count < 50)
            {
                Fail("Тест игрового кадра сделал слишком мало кадров: процессор занят другими программами");
                return;
            }
            var (fps, low) = FrameStats.Summarize(times);
            Value(BenchKeys.Fps, fps);
            Value(BenchKeys.LowFps, low);
        });
        Phase(BenchKeys.Archive, () => Value(BenchKeys.ArchiveSpeed, Rate(cpus, seconds * 0.2, ArchiveChunk)));
        Phase(BenchKeys.Single, () => Value(BenchKeys.SingleSpeed, Rate([mainCpu], seconds * 0.2, ArchiveChunk)));
        Phase(BenchKeys.Max, () => Value(BenchKeys.Gflops, Rate(cpus, seconds * 0.26, FmaChunk)));

        if (_error is not null)
        {
            StressWorker.Say("ERR " + _error);
            return 1;
        }
        StressWorker.Say("DONE");
        return 0;
    }

    static void Phase(string name, Action test)
    {
        if (_error is not null) return;
        StressWorker.Say("PHASE " + name);
        test();
    }

    static void Value(string key, double value) =>
        StressWorker.Say($"V {key} {value.ToString("R", CultureInfo.InvariantCulture)}");

    static void Heartbeat() => StressWorker.Say("HB");

    static void Fail(string error)
    {
        Interlocked.CompareExchange(ref _error, error, null);
        _stop = true;
    }

    /// <summary>Настоящая программа Windows: данные из жизни, и на одном ПК они одинаковы до и после подбора.</summary>
    static byte[] LoadFile()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var data = File.ReadAllBytes(File.Exists(path) ? path : Environment.ProcessPath!);
        while (data.Length < ChunkSize) data = [.. data, .. data];
        return data;
    }

    /// <summary>Сумма скоростей потоков в единицах, которые возвращает <paramref name="work"/>, за секунду реального времени.</summary>
    static double Rate(int[] cpus, double seconds, Func<Worker, double> work)
    {
        _stop = false;
        var rates = new double[cpus.Length];
        var threads = cpus.Select((cpu, index) => new Thread(() =>
        {
            try
            {
                StressWorker.Pin(cpu);
                var worker = new Worker(index);
                var clock = Stopwatch.StartNew();
                while (!_stop && clock.Elapsed.TotalSeconds < seconds * WarmUp) work(worker);
                // Каждый поток считает только целые блоки и своё точное время.
                var start = clock.Elapsed.TotalSeconds;
                var done = 0.0;
                do done += work(worker);
                while (!_stop && clock.Elapsed.TotalSeconds < seconds);
                rates[index] = done / (clock.Elapsed.TotalSeconds - start);
            }
            catch (Exception e) { Fail($"Сбой потока на логическом ядре {cpu}: {e.GetType().Name}"); }
        }) { IsBackground = true }).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads)
            while (!t.Join(1000)) Heartbeat();
        return rates.Sum();
    }

    sealed class Worker(int index)
    {
        public readonly byte[] Unpacked = new byte[ChunkSize];
        public readonly MemoryStream Packed = new(ChunkSize * 2);
        public int Position = index;
    }

    /// <summary>Сжимает кусок файла, распаковывает и сверяет. Возвращает мегабайты.</summary>
    static double ArchiveChunk(Worker w)
    {
        var chunks = _file.Length / ChunkSize;
        var source = _file.AsSpan(w.Position++ % chunks * ChunkSize, ChunkSize);
        w.Packed.SetLength(0);
        using (var deflate = new DeflateStream(w.Packed, CompressionLevel.Optimal, true)) deflate.Write(source);
        w.Packed.Position = 0;
        using (var inflate = new DeflateStream(w.Packed, CompressionMode.Decompress, true)) inflate.ReadExactly(w.Unpacked);
        if (!source.SequenceEqual(w.Unpacked)) Fail("После распаковки файл не совпал с исходным");
        return ChunkSize / 1e6;
    }

    /// <summary>Возвращает миллиарды операций с плавающей точкой.</summary>
    static double FmaChunk(Worker w)
    {
        for (var i = 0; i < 10; i++)
            if (StressWorker.FmaBlock() != _fma) Fail("Ошибка вычислений AVX2 при максимальной нагрузке");
        return 10 * StressWorker.FmaBlockFlops / 1e9;
    }
}
