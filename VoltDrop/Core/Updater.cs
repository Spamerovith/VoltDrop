using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VoltDrop.Core;

/// <summary>Проверенный файл и хеш, который покрыт подписью.</summary>
public sealed record VerifiedUpdate(string Path, string Hash);

public sealed record UpdateInfo(Version Version, string Notes, Uri Exe, Uri Signature, long Size);

/// <summary>
/// Обновление из релизов GitHub. Программа работает с правами администратора, поэтому одного HTTPS мало:
/// exe ставится, только если подписан ключом автора. Подпись охватывает и номер версии,
/// так что старый подписанный exe нельзя выдать за новый.
/// </summary>
public sealed class Updater(HttpClient http, string publicKeyPem, Version current, string folder)
{
    public const string Repository = "Spamerovith/VoltDrop";
    public const string ExeName = "VoltDrop.exe", SignatureName = "VoltDrop.exe.sig";
    const long MaxExeSize = 200L * 1024 * 1024;
    const int MaxSignatureSize = 1024;

    public const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEePVdcmxoNnTBGK2rv8o4EJAYJ/YC
        ElOQsGj3guXNgT0mYP9qE16ayaF3KUrFd8p0ELecEmmGpXu9nLPIlbflPA==
        -----END PUBLIC KEY-----
        """;

    public static Version CurrentVersion { get; } = Normalize(typeof(Updater).Assembly.GetName().Version!);

    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VoltDrop-Updater");
        return http;
    }

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Новая версия или null, если установлена последняя. Сетевые ошибки бросает как TuneException.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // релизов пока нет
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return Parse(json.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException
                                      or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TuneException("Не удалось проверить обновления: GitHub не ответил. Проверь интернет и попробуй позже.");
        }
    }

    UpdateInfo? Parse(JsonElement release)
    {
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out var parsed)) return null;
        var version = Normalize(parsed);
        if (version <= current) return null;

        Uri? exe = null, signature = null;
        long size = 0;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            if (name is not (ExeName or SignatureName)) continue;
            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            // Качаем только из своего репозитория, что бы ни было написано в ответе.
            if (url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" ||
                !url.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase)) return null;
            if (name == ExeName) (exe, size) = (url, asset.GetProperty("size").GetInt64());
            else signature = url;
        }
        if (exe is null || signature is null || size is <= 0 or > MaxExeSize) return null; // релиз ещё не догрузили
        var notes = release.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        return new UpdateInfo(version, notes.Trim(), exe, signature, size);
    }

    /// <summary>Скачивает exe в защищённую папку и проверяет подпись. Возвращает проверенный файл.</summary>
    public async Task<VerifiedUpdate> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "VoltDrop.new.exe");
        try
        {
            var signature = await GetSignatureAsync(info.Signature, ct);
            using (var response = await http.GetAsync(info.Exe, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct)) > 0)
                {
                    total += read;
                    if (total > info.Size) throw new TuneException("Файл обновления больше заявленного. Установка отменена.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report((double)total / info.Size);
                }
            }
            var hash = Hash(file);
            if (!Verify(publicKeyPem, info.Version, hash, signature))
                throw new TuneException("Подпись обновления не совпала: файл повреждён или подменён. Установка отменена.");
            return new VerifiedUpdate(file, hash);
        }
        catch (Exception e)
        {
            TryDelete(file);
            if (e is HttpRequestException or TimeoutException || e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TuneException("Обновление не скачалось: пропало соединение. Попробуй ещё раз.");
            throw;
        }
    }

    async Task<byte[]> GetSignatureAsync(Uri url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxSignatureSize];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        try { return Convert.FromBase64String(Encoding.ASCII.GetString(buffer, 0, length).Trim()); }
        catch (FormatException) { throw new TuneException("Подпись обновления повреждена. Установка отменена."); }
    }

    static byte[] Message(Version version, string hash) => Encoding.UTF8.GetBytes($"VoltDrop|{Normalize(version)}|{hash}");

    public static string Sign(ECDsa key, Version version, string hash) =>
        Convert.ToBase64String(key.SignData(Message(version, hash), HashAlgorithmName.SHA256));

    public static bool Verify(string publicKeyPem, Version version, string hash, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        return key.VerifyData(Message(version, hash), signature, HashAlgorithmName.SHA256);
    }

    public static string Hash(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    static string OldPath(string exe) => Path.Combine(Path.GetDirectoryName(exe)!, "VoltDrop.old.exe");

    /// <summary>
    /// Подменяет запущенный exe: Windows разрешает переименовать его, но не перезаписать.
    /// Если новый файл встать не смог, старый возвращается на место.
    /// </summary>
    public static void Swap(string exe, string verified)
    {
        var old = OldPath(exe);
        File.Delete(old);
        File.Move(exe, old);
        try { File.Copy(verified, exe); }
        catch
        {
            Rollback(exe);
            throw;
        }
    }

    public static void Rollback(string exe)
    {
        var old = OldPath(exe);
        if (!File.Exists(old)) return;
        File.Delete(exe);
        File.Move(old, exe);
    }

    /// <summary>
    /// Запускает новый exe без окна UAC. Пока файл открыт без права записи и удаления, его нельзя подменить
    /// между проверкой и запуском, даже если программа лежит в обычной папке.
    /// </summary>
    public static void StartVerified(string exe, string expectedHash, IEnumerable<string> arguments)
    {
        using var locked = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(locked)) != expectedHash)
            throw new TuneException("Новый файл изменился перед запуском. Обновление отменено.");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        using var process = Process.Start(info) ?? throw new TuneException("Новая версия не запустилась.");
    }

    /// <summary>Убирает файлы прошлого обновления.</summary>
    public static void CleanUp(string exe, string folder)
    {
        TryDelete(OldPath(exe));
        TryDelete(Path.Combine(folder, "VoltDrop.new.exe"));
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
