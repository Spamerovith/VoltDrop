using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoltDrop.Core;

/// <summary>
/// Состояние, которое переживает внезапную перезагрузку: запись идёт мимо кэша во временный файл,
/// затем он атомарно заменяет основной с ожиданием сброса на диск.
/// </summary>
public sealed class StateStore
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly bool _adminOnly;
    readonly string _path;
    readonly object _lock = new();

    public AppState State { get; private set; } = new();

    public StateStore(string directory, bool adminOnly)
    {
        _adminOnly = adminOnly;
        _path = Path.Combine(directory, "state.json");
        Directory.CreateDirectory(directory);
        if (adminOnly) Protect(directory);
        Load();
    }

    void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            State = JsonSerializer.Deserialize<AppState>(File.ReadAllText(_path), Json)
                    ?? throw new JsonException("empty");
            if (State.LegacyProfile is { } legacy)
            {
                State.Profile = legacy;
                State.LegacyProfile = null;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or NotSupportedException)
        {
            // Нечитаемое состояние считаем следом сбоя и ничего сами не применяем.
            try { File.Copy(_path, _path + ".damaged", true); } catch (IOException) { }
            State = new AppState
            {
                PausedReason = "Файл состояния повреждён, возможно из-за аварийной перезагрузки. Профиль сброшен, подбор нужно повторить.",
            };
        }
    }

    /// <summary>Возвращает управление, только когда данные физически на диске.</summary>
    public void Save()
    {
        lock (_lock)
        {
            var tmp = _path + ".tmp";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(State, Json);
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                f.Write(bytes);
                f.Flush(true);
            }
            if (_adminOnly) SetAdminOwner(tmp);
            if (!MoveFileEx(tmp, _path, ReplaceExisting | WriteThrough))
                throw new IOException("Не удалось сохранить состояние на диск.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    /// <summary>Политика Windows может делать владельцем самого пользователя, поэтому задаём владельца явно.</summary>
    static void SetAdminOwner(string path)
    {
        var file = new FileInfo(path);
        var acl = file.GetAccessControl(AccessControlSections.Owner);
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        file.SetAccessControl(acl);
    }

    /// <summary>Менять файлы могут только администраторы: их читает процесс с повышенными правами.</summary>
    static void Protect(string directory)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var acl = new DirectorySecurity();
        acl.SetOwner(admins);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(acl);

        // Если папку заранее подготовил обычный пользователь, файлам в ней доверять нельзя.
        foreach (var file in new DirectoryInfo(directory).GetFiles())
        {
            var owner = file.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (!admins.Equals(owner) && !system.Equals(owner)) file.Delete();
        }
    }

    const uint ReplaceExisting = 1, WriteThrough = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MoveFileEx(string from, string to, uint flags);
}
