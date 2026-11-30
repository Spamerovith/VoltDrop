using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace VoltDrop.Core;

/// <summary>
/// Автозапуск через планировщик: задача «при входе в систему» с правами администратора, без окна UAC.
/// Задача запускает копию из Program Files. Если бы она запускала exe из обычной папки, любая программа
/// могла бы подменить файл и получить права администратора.
/// Минуту после старта отсчитывает сама программа (ключ --autostart), см. <see cref="Controller"/>.
/// </summary>
public static class Autostart
{
    public const string Argument = "--autostart";
    const string TaskName = "VoltDrop";

    public static string InstalledExe { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VoltDrop", "VoltDrop.exe");

    public static bool IsEnabled() => Schtasks("/query", "/tn", TaskName) == 0;

    public static void Enable()
    {
        InstallCopy();
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        // XML лежит рядом с копией: в Program Files его не подменит обычная программа.
        var file = Path.Combine(Path.GetDirectoryName(InstalledExe)!, "task.xml");
        File.WriteAllText(file, BuildXml(sid, InstalledExe), Encoding.Unicode);
        try
        {
            if (Schtasks("/create", "/tn", TaskName, "/xml", file, "/f") != 0)
                throw new TuneException("Планировщик Windows не принял задачу автозапуска.");
        }
        finally { File.Delete(file); }
    }

    public static void Disable()
    {
        if (IsEnabled() && Schtasks("/delete", "/tn", TaskName, "/f") != 0)
            throw new TuneException("Не удалось удалить задачу автозапуска.");
    }

    /// <summary>
    /// Обновляет копию, если запущена другая сборка. Более новую копию не трогает: иначе старый exe,
    /// запущенный вручную, откатил бы уже установленное обновление.
    /// </summary>
    public static void InstallCopy()
    {
        var source = Environment.ProcessPath!;
        if (string.Equals(source, InstalledExe, StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(InstalledExe)!);
        if (File.Exists(InstalledExe) &&
            (IsNewer(InstalledExe, source) || Updater.Hash(source) == Updater.Hash(InstalledExe))) return;
        File.Copy(source, InstalledExe, true);
    }

    static bool IsNewer(string candidate, string than) => FileVersion(candidate) > FileVersion(than);

    static Version FileVersion(string path)
    {
        var v = FileVersionInfo.GetVersionInfo(path);
        return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
    }

    public static string BuildXml(string sid, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>VoltDrop: запуск при входе в Windows. К процессору обращается только через минуту.</Description></RegistrationInfo>
          <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{sid}</UserId></LogonTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>5</Priority>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{Argument}</Arguments></Exec></Actions>
        </Task>
        """;

    static int Schtasks(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        if (p.WaitForExit(15_000)) return p.ExitCode;
        p.Kill();
        return -1;
    }
}
