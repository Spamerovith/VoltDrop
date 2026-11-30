using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using VoltDrop.Core;

namespace VoltDrop.Hardware;

/// <summary>
/// Доступ к MSR через установленный PawnIO и официальный подписанный модуль IntelMSR 0.2.12.
/// Модуль пропускает только короткий список регистров. Свой драйвер программа не ставит.
/// </summary>
public sealed unsafe class PawnIo : IDisposable
{
    IntPtr _handle;
    delegate* unmanaged[Stdcall]<IntPtr*, int> _open;
    delegate* unmanaged[Stdcall]<IntPtr, byte*, nuint, int> _load;
    delegate* unmanaged[Stdcall]<IntPtr, byte*, ulong*, nuint, ulong*, nuint, nuint*, int> _execute;
    delegate* unmanaged[Stdcall]<IntPtr, int> _close;

    public string? Open()
    {
        if (_handle != IntPtr.Zero) return null;
        var dll = FindLibrary();
        if (dll is null) return "Драйвер PawnIO не установлен. Установи его с официального сайта pawnio.eu.";
        if (!NativeLibrary.TryLoad(dll, out var lib)) return "Не удалось загрузить PawnIOLib.dll.";
        try
        {
            _open = (delegate* unmanaged[Stdcall]<IntPtr*, int>)NativeLibrary.GetExport(lib, "pawnio_open");
            _load = (delegate* unmanaged[Stdcall]<IntPtr, byte*, nuint, int>)NativeLibrary.GetExport(lib, "pawnio_load");
            _execute = (delegate* unmanaged[Stdcall]<IntPtr, byte*, ulong*, nuint, ulong*, nuint, nuint*, int>)NativeLibrary.GetExport(lib, "pawnio_execute");
            _close = (delegate* unmanaged[Stdcall]<IntPtr, int>)NativeLibrary.GetExport(lib, "pawnio_close");
        }
        catch (EntryPointNotFoundException)
        {
            return "Эта версия PawnIO не подходит. Обнови её с pawnio.eu.";
        }

        IntPtr handle;
        var hr = _open(&handle);
        if (hr < 0)
            return hr == unchecked((int)0x80070005)
                ? "Нет доступа к PawnIO: запусти VoltDrop от имени администратора."
                : $"PawnIO не отвечает (0x{hr:X8}).";
        _handle = handle;

        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("IntelMSR.bin")!;
        var blob = new byte[resource.Length];
        resource.ReadExactly(blob);
        fixed (byte* p = blob) hr = _load(_handle, p, (nuint)blob.Length);
        if (hr >= 0) return null;
        Dispose();
        return $"PawnIO не принял модуль IntelMSR (0x{hr:X8}). Обнови PawnIO с pawnio.eu.";
    }

    /// <summary>Путь берём только из HKLM и Program Files: библиотеку грузит процесс с правами администратора.</summary>
    static string? FindLibrary()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
        var dir = key?.GetValue("InstallLocation") as string;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO");
        var dll = Path.Combine(dir.Trim('"'), "PawnIOLib.dll");
        return Path.IsPathFullyQualified(dll) && File.Exists(dll) ? dll : null;
    }

    public ulong Read(uint msr)
    {
        ulong input = msr, output = 0;
        Execute("ioctl_read_msr"u8, &input, 1, &output, 1, msr, "чтения");
        return output;
    }

    public void Write(uint msr, ulong value)
    {
        var input = stackalloc ulong[2] { msr, value };
        Execute("ioctl_write_msr"u8, input, 2, null, 0, msr, "записи");
    }

    void Execute(ReadOnlySpan<byte> name, ulong* input, nuint inCount, ulong* output, nuint outCount, uint msr, string what)
    {
        if (_handle == IntPtr.Zero) throw new TuneException("Драйвер PawnIO не открыт.");
        nuint returned = 0;
        int hr;
        // u8-литералы завершаются нулём, поэтому годятся как C-строки.
        fixed (byte* n = name) hr = _execute(_handle, n, input, inCount, output, outCount, &returned);
        if (hr < 0) throw new TuneException($"Отказ {what} MSR 0x{msr:X} (0x{hr:X8}).");
        if (returned < outCount) throw new TuneException($"Неполный ответ при чтении MSR 0x{msr:X}.");
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) _close(_handle);
        _handle = IntPtr.Zero;
    }
}
