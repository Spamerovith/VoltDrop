using System.Security.Cryptography;
using VoltDrop.Core;

/// <summary>Подпись релизов. Приватный ключ хранится вне репозитория, путь к нему передаёт release.ps1.</summary>
static class ReleaseTool
{
    /// <summary>Создаёт пару ключей и печатает публичный. Существующий ключ не перезаписывает.</summary>
    public static int KeyGen(string path)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
            file.Write(key.ExportPkcs8PrivateKeyPem());
        Console.WriteLine(key.ExportSubjectPublicKeyInfoPem());
        return 0;
    }

    /// <summary>Подписывает exe и сверяет подпись с публичным ключом, вшитым в программу.</summary>
    public static int Sign(string exe, string version, string keyPath)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(keyPath));
        var v = Version.Parse(version);
        var hash = Updater.Hash(exe);
        var signature = Updater.Sign(key, v, hash);
        if (!Updater.Verify(Updater.PublicKey, v, hash, Convert.FromBase64String(signature)))
        {
            Console.Error.WriteLine("Ключ не подходит к публичному ключу в программе: пользователи не смогут обновиться.");
            return 1;
        }
        File.WriteAllText(exe + ".sig", signature);
        return 0;
    }
}
