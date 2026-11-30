using System.Diagnostics;
using System.Text;
using VoltDrop.Core;
using VoltDrop.Stress;

namespace VoltDrop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--stress" or "--bench", _, ..])
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            return args[0] == "--bench" ? Benchmark.Run(args[1..]) : StressWorker.Run(args[1..]);
        }

        var updatedIndex = Array.IndexOf(args, UpdateFlow.UpdatedArgument);
        if (updatedIndex >= 0 && updatedIndex + 1 < args.Length && int.TryParse(args[updatedIndex + 1], out var oldPid))
            WaitForExit(oldPid);

        var demo = args.Contains("--demo");
        var autostart = args.Contains(Autostart.Argument);
        var suffix = demo ? ".Demo" : "";

        Mutex mutex;
        EventWaitHandle show;
        bool first;
        try
        {
            mutex = new Mutex(false, @"Global\VoltDrop.Instance" + suffix, out first);
            show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\VoltDrop.Show" + suffix);
        }
        catch (UnauthorizedAccessException) { return 0; } // программа уже открыта у другого пользователя

        using (mutex)
        using (show)
        {
            if (!first)
            {
                // Второй запуск только показывает окно. Минуту ожидания после автозапуска он не сбрасывает.
                if (!autostart) show.Set();
                return 0;
            }
            var app = new App();
            app.Configure(demo, autostart, updatedIndex >= 0, show);
            app.InitializeComponent();
            return app.Run();
        }
    }

    /// <summary>После обновления ждём выхода старой версии: процессором должна управлять только одна.</summary>
    static void WaitForExit(int pid)
    {
        try
        {
            using var old = Process.GetProcessById(pid);
            old.WaitForExit(20_000);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
