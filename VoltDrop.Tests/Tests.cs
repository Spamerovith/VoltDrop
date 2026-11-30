using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using VoltDrop.Core;
using VoltDrop.Hardware;
using VoltDrop.Stress;

// Автотесты без внешних библиотек. Железо не трогают: вместо него работает SimHardware.
if (args is ["--stress", ..])
{
    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
    return StressWorker.Run(args[1..]);
}

Console.OutputEncoding = Encoding.UTF8;
if (args is ["--keygen", var newKey]) return ReleaseTool.KeyGen(newKey);
if (args is ["--sign", var signExe, var signVersion, var signKey]) return ReleaseTool.Sign(signExe, signVersion, signKey);
if (args is ["--score", var runs, var length])
{
    // Повторяемость замера: разброс должен быть заметно меньше порога CEP (5%).
    var scores = new List<double>();
    for (var i = 0; i < int.Parse(runs); i++)
    {
        var r = await new StressRunner().RunAsync(int.Parse(length), "", _ => { }, default);
        Console.WriteLine(r.Ok ? $"{r.Score:0.0}" : r.Error);
        scores.Add(r.Score);
    }
    Console.WriteLine($"разброс {(scores.Max() / scores.Min() - 1) * 100:0.00}%");
    return 0;
}

var root = Path.Combine(Path.GetTempPath(), "VoltDropTests-" + Guid.NewGuid().ToString("N"));
int passed = 0, failed = 0;

StateStore Store(string name) => new(Path.Combine(root, name), false);
Controller Make(SimHardware hw, StateStore store, TimeSpan delay = default) => new(hw, hw, hw, store, delay, 0);
SimHardware Sim(int failsAt = -70) => new() { FailsAtMv = failsAt, SecondsScale = 0 };
void Quick(StateStore s) => s.State.Settings = new TuneSettings { StepMv = 10, LimitMv = -100, TestSeconds = 1 };
string Print(SimHardware hw)
{
    var o = hw.ReadOriginal();
    return $"{hw.MachineId}|{OcMailbox.GetOffsetRaw(o.Domains[0])}|{OcMailbox.GetOffsetRaw(o.Domains[2])}";
}
Profile Saved(SimHardware hw, int mv = -40) => new() { Value = mv, Enabled = true, Confirmed = true, Fingerprint = Print(hw) };

void Check(bool ok, string what)
{
    if (!ok) throw new Exception(what);
}

async Task Test(string name, Func<string, Task> body)
{
    try
    {
        await body(Guid.NewGuid().ToString("N"));
        passed++;
        Console.WriteLine($"  OK   {name}");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($" FAIL  {name}: {e.Message}");
    }
}

// --- Почтовый ящик и лимиты ---
await Test("Смещение кодируется как в известных реализациях (-50 мВ = 0xF9A00000)", _ =>
{
    Check(OcMailbox.WithOffset(0, OcMailbox.MvToRaw(-50)) == 0xF9A00000, $"{OcMailbox.WithOffset(0, OcMailbox.MvToRaw(-50)):X}");
    var kept = OcMailbox.WithOffset(0x000ABC36, -51);
    Check((kept & 0x1FFFFF) == 0xABC36 && OcMailbox.GetOffsetRaw(kept) == -51, "потеряны чужие биты");
    return Task.CompletedTask;
});
await Test("Команды ящика: 0x10 и 0x11, бит занятости, домен, код ответа", _ =>
{
    var sent = new List<ulong>();
    ulong reg = 0;
    var box = new OcMailbox(_ => reg, (_, v) => { sent.Add(v); reg = 0x1234; });
    Check(box.Read(2) == 0x1234 && sent[0] == 0x8000021000000000, $"{sent[0]:X}");
    Check(box.Write(0, 0xF9A00000) == 0 && sent[1] == 0x80000011F9A00000, $"{sent[1]:X}");
    var rejecting = new OcMailbox(_ => reg, (_, _) => reg = 6UL << 32);
    Check(rejecting.Write(0, 1) == 6, "код отказа потерян");
    return Task.CompletedTask;
});
await Test("Повышение напряжения и выход за пределы запрещены", _ =>
{
    foreach (var (data, mv) in new[] { (0u, 1), (0u, -151), (OcMailbox.WithOffset(0, -150), -100) })
    {
        var thrown = false;
        try { OcMailbox.TargetRaw(data, mv); } catch (TuneException) { thrown = true; }
        Check(thrown, $"пропущено {mv} мВ");
    }
    return Task.CompletedTask;
});
await Test("Лимит мощности только опускается, прочие биты сохраняются", _ =>
{
    const ulong original = 125UL << 3 | 1UL << 15 | 0x5CUL << 17 | (4095UL << 3 | 1UL << 15) << 32;
    var v = PowerLimit.Lower(original, 200, 3);
    Check((v & 0x7FFF) == 125 << 3, "PL1 поднялся");
    Check((v >> 32 & 0x7FFF) == 200 << 3, "PL2 не опустился");
    Check((v >> 17 & 0x7F) == 0x5C, "Tau изменился");
    return Task.CompletedTask;
});
await Test("Ревизия микрокода: 4 и 8 байт", _ =>
{
    Check(SystemInfo.ParseMicrocode([0x20, 1, 0, 0]) == 0x120, "4 байта");
    Check(SystemInfo.ParseMicrocode([0, 0, 0, 0, 0x2B, 1, 0, 0]) == 0x12B, "8 байт");
    return Task.CompletedTask;
});

// --- Автозапуск ---
await Test("Пауза автозапуска ровно 60 секунд", _ =>
{
    Check(Limits.AutostartDelay == TimeSpan.FromSeconds(60), Limits.AutostartDelay.ToString());
    return Task.CompletedTask;
});
await Test("Автозапуск: во время паузы драйвер не открывается, после неё профиль применяется", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var c = Make(hw, store, TimeSpan.FromMilliseconds(900));
    var run = c.StartAsync();
    await Task.Delay(500);
    Check(c.Phase == AppPhase.Waiting && hw.OpenCount == 0 && hw.Writes == 0, "железо тронуто во время паузы");
    await c.ApplyAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(hw.OpenCount == 0 && hw.Writes == 0, "команда обошла паузу");
    await run;
    Check(hw.OpenCount == 1 && hw.Delta == -40 && store.State.GuardActive, "профиль не применён после паузы");
});
await Test("Ручной запуск применяет профиль сразу", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var clock = Stopwatch.StartNew();
    await Make(hw, store).StartAsync();
    Check(hw.Delta == -40 && clock.ElapsedMilliseconds < 1000, $"{hw.Delta} мВ за {clock.ElapsedMilliseconds} мс");
});
await Test("Во время паузы можно отказаться от применения", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var c = Make(hw, store, TimeSpan.FromMinutes(1));
    var run = c.StartAsync();
    c.FinishWaiting(false);
    await run;
    Check(hw.OpenCount == 1 && hw.Writes == 0 && !store.State.GuardActive, "профиль всё равно применён");
});
await Test("Выход во время паузы не стирает след прошлого сбоя", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    store.State.GuardActive = true;
    store.Save();
    var c = Make(hw, store, TimeSpan.FromMinutes(1));
    var run = c.StartAsync();
    c.Shutdown();
    await run;
    Check(Store(n).State.GuardActive && hw.OpenCount == 0, "след сбоя потерян");
});

// --- Страж ---
await Test("Страж уже на диске в момент записи в процессор", async n =>
{
    var onDisk = false;
    var hw = new SimHardware { SecondsScale = 0, BeforeWrite = () => onDisk = Store(n).State.GuardActive };
    var store = Store(n);
    store.State.Profile = Saved(hw);
    await Make(hw, store).StartAsync();
    Check(hw.Writes == 1 && onDisk, "запись опередила стража");
});
await Test("Сбой при активном профиле: ни следующий, ни третий запуск его не включает", async n =>
{
    var first = Sim();
    var store = Store(n);
    store.State.Profile = Saved(first);
    await Make(first, store).StartAsync(); // дальше «падение»: Shutdown не вызван
    for (uint boot = 2; boot <= 3; boot++)
    {
        var hw = new SimHardware { SecondsScale = 0, BootId = boot };
        var next = Store(n);
        await Make(hw, next, TimeSpan.FromMilliseconds(50)).StartAsync();
        Check(hw.Writes == 0 && next.State.PausedReason is not null, $"загрузка {boot}: профиль включился сам");
    }
    var manual = new SimHardware { SecondsScale = 0, BootId = 4 };
    var last = Store(n);
    var c = Make(manual, last);
    await c.StartAsync();
    await c.ApplyAsync();
    Check(manual.Delta == -40 && last.State.PausedReason is null, "вручную не применился");
});
await Test("Штатный выход возвращает заводские значения, следующий запуск применяет профиль", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var c = Make(hw, store);
    await c.StartAsync();
    c.Shutdown();
    Check(hw.Delta == 0 && !Store(n).State.GuardActive, "не вернулись заводские значения");
    var next = new SimHardware { SecondsScale = 0, BootId = 2 };
    await Make(next, Store(n)).StartAsync();
    Check(next.Delta == -40, "профиль не применился");
});
await Test("Если вернуть значения не удалось, страж остаётся", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var c = Make(hw, store);
    await c.StartAsync();
    hw.FailRestore = true;
    c.Shutdown();
    Check(Store(n).State.GuardActive, "страж снят без возврата значений");
});
await Test("После обновления BIOS старый профиль не применяется", async n =>
{
    var store = Store(n);
    store.State.Profile = Saved(Sim());
    var hw = new SimHardware { SecondsScale = 0, MachineId = "Другой BIOS" };
    await Make(hw, store).StartAsync();
    Check(hw.Writes == 0 && store.State.PausedReason is not null, "применён чужой профиль");
});
await Test("Повреждённое состояние: ничего не применяется", async n =>
{
    Store(n);
    File.WriteAllText(Path.Combine(root, n, "state.json"), "{\0\0\0");
    var hw = Sim();
    var store = Store(n);
    await Make(hw, store).StartAsync();
    Check(hw.Writes == 0 && store.State.PausedReason is not null, "сбой не замечен");
});
await Test("Исходные значения не снимаются повторно за одну загрузку", async n =>
{
    var hw = new SimHardware(-20) { SecondsScale = 0 };
    var store = Store(n);
    store.State.Profile = Saved(hw);
    await Make(hw, store).StartAsync(); // программу сняли через диспетчер задач
    var again = Store(n);
    var c = Make(hw, again);
    await c.StartAsync();
    Check(hw.Delta == 0, "остаток старого профиля не убран");
    await c.ApplyAsync();
    Check(OcMailbox.GetOffsetRaw(hw.ReadOriginal().Domains[0]) == -20 + OcMailbox.MvToRaw(-40), "смещения сложились дважды");
});
await Test("После сна профиль возвращается только после паузы", async n =>
{
    var hw = Sim();
    var store = Store(n);
    store.State.Profile = Saved(hw);
    var c = Make(hw, store);
    await c.StartAsync();
    var resume = c.OnResumeAsync(TimeSpan.FromMilliseconds(400));
    await Task.Delay(150);
    Check(hw.Writes == 1, "запись до конца паузы");
    await resume;
    Check(hw.Writes == 2, "профиль не вернулся");
});

// --- Подбор ---
await Test("Подбор откатывается на последнее стабильное значение и применяет его", async n =>
{
    var hw = Sim();
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    var s = Store(n).State;
    Check(hw.Delta == -60 && s.Profile is { Value: -60, Confirmed: true, Enabled: true }, $"{hw.Delta}, {s.Profile?.Value}. {c.Message}");
    Check(s is { GuardActive: true, Tuning: null } && s.History.Count == 8, $"шагов {s.History.Count}");
});
await Test("Запас поднимает итоговое напряжение", async n =>
{
    var hw = Sim();
    var store = Store(n);
    Quick(store);
    store.State.Settings.MarginMv = 20;
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(hw.Delta == -40, $"{hw.Delta}");
});
await Test("Перед каждым тестом проверяемое значение уже на диске", async n =>
{
    var bad = 0;
    var hw = new SimHardware
    {
        SecondsScale = 0,
        OnTest = mv => { if (Store(n).State.Tuning is not { } j || j.Current != mv) bad++; },
    };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(bad == 0, $"расхождений: {bad}");
});
await Test("Зависание на −70 мВ: после перезагрузки остаётся −60 мВ, подбор не повторяется", async n =>
{
    var store = Store(n);
    var hw = new SimHardware { SecondsScale = 0, BootId = 2 };
    store.State.Tuning = new TuningJournal { Phase = TunePhase.Testing, Current = -70, LastStable = -60, Fingerprint = Print(hw) };
    store.Save();
    var next = Store(n);
    var c = Make(hw, next, TimeSpan.FromMilliseconds(400));
    var run = c.StartAsync();
    await Task.Delay(150);
    Check(hw.OpenCount == 0 && next.State.Tuning is not null, "журнал разобран до конца паузы");
    await run;
    Check(hw.Delta == -60 && next.State is { Tuning: null, GuardActive: true }, $"{hw.Delta}");
    Check(next.State.Profile is { Value: -60, Confirmed: false }, "профиль не тот");

    // Если и это значение уронит ПК, третьей попытки не будет.
    var third = new SimHardware { SecondsScale = 0, BootId = 3 };
    await Make(third, Store(n)).StartAsync();
    Check(third.Writes == 0, "цепочка перезагрузок не прервана");
});
await Test("Зависание на контрольном тесте −60 мВ: берётся −50 мВ", _ =>
{
    var p = Tuner.FromInterrupted(new TuningJournal { Phase = TunePhase.Confirm, Current = -60, LastStable = -60 }, "");
    Check(p?.Value == -50, $"{p?.Value}");
    return Task.CompletedTask;
});
await Test("Сбой на первом же шаге: остаются заводские значения", async n =>
{
    var store = Store(n);
    store.State.Tuning = new TuningJournal { Phase = TunePhase.Testing, Current = -10 };
    store.Save();
    var hw = new SimHardware { SecondsScale = 0, BootId = 2 };
    var next = Store(n);
    await Make(hw, next).StartAsync();
    Check(hw.Writes == 0 && next.State.Profile is null, "применён несуществующий профиль");
});
await Test("Сбой на заводских настройках останавливает автоматику", async n =>
{
    var store = Store(n);
    store.State.Profile = Saved(Sim());
    store.State.Tuning = new TuningJournal { Phase = TunePhase.Baseline };
    store.Save();
    var hw = new SimHardware { SecondsScale = 0, BootId = 2 };
    var next = Store(n);
    await Make(hw, next).StartAsync();
    Check(hw.Writes == 0 && next.State.PausedReason is not null, "автоматика не остановлена");
});
await Test("UVP: запись принята, но напряжение прежнее — подбор отменён", async n =>
{
    var hw = new SimHardware { SecondsScale = 0, Uvp = true };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(store.State is { Profile: null, Tuning: null } && hw.Delta == 0 && c.Message.Contains("Undervolt Protection"), c.Message);
});
await Test("CEP: падение скорости без перегрева заканчивает подбор", async n =>
{
    var hw = new SimHardware { SecondsScale = 0, FailsAtMv = -1000, SlowAtMv = -50 };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(hw.Delta == -40 && store.State.History[^1].Outcome == StepOutcome.Slower, $"{hw.Delta}");
});
await Test("Шум замера 5%: ложного срабатывания CEP нет", async n =>
{
    var hw = new SimHardware { SecondsScale = 0, Noise = 0.05 };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(hw.Delta == -60, $"{hw.Delta}. {c.Message}");
});
await Test("Шум замера 15%: подбор отменён до снижения напряжения", async n =>
{
    var lowest = 0;
    var hw = new SimHardware { SecondsScale = 0, Noise = 0.15, OnTest = mv => lowest = Math.Min(lowest, mv) };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(lowest == 0 && hw.Delta == 0 && store.State.Profile is null && c.Message.Contains("мешают"), c.Message);
});
await Test("Остановка вручную возвращает заводские значения и сохраняет прогресс", async n =>
{
    Controller? c = null;
    var hw = new SimHardware { SecondsScale = 0.05, OnTest = mv => { if (mv == -40) c!.StopTuning(); } };
    var store = Store(n);
    Quick(store);
    c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(hw.Delta == 0 && store.State is { GuardActive: false, Tuning: null, Profile: { Value: -30, Enabled: false } }, $"{hw.Delta}, {store.State.Profile?.Value}");
});
await Test("Выход во время подбора возвращает заводские значения", async n =>
{
    var hw = new SimHardware { SecondsScale = 0.3 };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    var run = c.TuneAsync(TuneMode.Offset);
    while (hw.Delta > -20 || store.State.Tuning?.Phase != TunePhase.Testing) await Task.Delay(5);
    c.Shutdown();
    await run;
    Check(hw.Delta == 0 && Store(n).State is { Tuning: null, GuardActive: false }, "остались следы подбора");
});
await Test("Напряжение заблокировано: режим мощности всё равно работает", async n =>
{
    var hw = new SimHardware { SecondsScale = 1.2, OffsetBlocked = "закрыто" };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Power);
    Check(store.State.Profile is { Mode: TuneMode.Power, Value: > 180 and < 240 } p && hw.Watts == p.Value, $"{store.State.Profile?.Value}. {c.Message}");
    await c.ResetAsync();
    Check(hw.Watts == 253 && !store.State.GuardActive, "лимит не вернулся");
});

await Test("Оценка времени: режимы «Быстро», «Обычно», «Тщательно» и «Мощность»", _ =>
{
    TimeSpan Max(int step, int seconds, TuneMode mode) => TunePlan.Max(new() { StepMv = step, LimitMv = -100, TestSeconds = seconds }, mode);
    Check(Max(15, 60, TuneMode.Offset) == TimeSpan.FromMinutes(10), "быстро");
    Check(Max(10, 180, TuneMode.Offset) == TimeSpan.FromMinutes(42), "обычно");
    Check(Max(5, 600, TuneMode.Offset) == TimeSpan.FromMinutes(240), "тщательно");
    Check(Max(10, 180, TuneMode.Power) == TimeSpan.FromMinutes(21), "мощность");
    return Task.CompletedTask;
});
await Test("Оставшееся время не растёт и к контрольному тесту доходит до нуля", async n =>
{
    var left = new List<TimeSpan>();
    var hw = new SimHardware { SecondsScale = 0, FailsAtMv = -1000 };
    var store = Store(n);
    Quick(store);
    var c = Make(hw, store);
    c.Progress += p => left.Add(p.After + p.Planned);
    await c.StartAsync();
    await c.TuneAsync(TuneMode.Offset);
    Check(left[0] == TimeSpan.FromSeconds(14) && left[^1] == TimeSpan.FromSeconds(2), string.Join(" ", left.Select(x => x.TotalSeconds)));
    Check(left.Zip(left.Skip(1)).All(x => x.Second <= x.First), string.Join(" ", left.Select(x => x.TotalSeconds)));
});

// --- Обновление ---
using var releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var strangerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var payload = RandomNumberGenerator.GetBytes(300_000);
var payloadHash = Convert.ToHexString(SHA256.HashData(payload));
const string Files = "https://github.com/Spamerovith/VoltDrop/releases/download/v1.2.0/";
string Release(string tag, string files = Files, bool sig = true) =>
    $$"""{"tag_name":"{{tag}}","body":"Что нового","assets":[{"name":"VoltDrop.exe","size":300000,"browser_download_url":"{{files}}VoltDrop.exe"}""" +
    (sig ? $$""",{"name":"VoltDrop.exe.sig","size":96,"browser_download_url":"{{files}}VoltDrop.exe.sig"}""" : "") + "]}";
Updater MakeUpdater(string n, string json, byte[]? exe = null, string? signature = null) => new(
    new HttpClient(new Stub(url =>
        url.EndsWith(".sig") ? Encoding.ASCII.GetBytes(signature ?? Updater.Sign(releaseKey, new Version(1, 2, 0), payloadHash))
        : url.EndsWith(".exe") ? exe ?? payload
        : Encoding.UTF8.GetBytes(json))),
    releaseKey.ExportSubjectPublicKeyInfoPem(), new Version(1, 1, 0), Path.Combine(root, n));
async Task Rejected(string n, Updater updater)
{
    var info = await updater.CheckAsync();
    var rejected = false;
    try { await updater.DownloadAsync(info!); } catch (TuneException) { rejected = true; }
    Check(rejected && !File.Exists(Path.Combine(root, n, "VoltDrop.new.exe")), "файл принят или остался на диске");
}

await Test("Обновление предлагается только для более новой и полностью выложенной версии", async n =>
{
    Check((await MakeUpdater(n, Release("v1.2.0")).CheckAsync())?.Version == new Version(1, 2, 0), "новая не найдена");
    foreach (var json in new[] { Release("v1.1.0"), Release("v1.0.9"), Release("latest"), Release("v1.2.0", sig: false) })
        Check(await MakeUpdater(n, json).CheckAsync() is null, json);
});
await Test("Ссылка на чужой сайт или репозиторий не принимается", async n =>
{
    foreach (var files in new[] { "https://example.com/Spamerovith/VoltDrop/releases/download/", "https://github.com/evil/VoltDrop/releases/download/", Files.Replace("https", "http") })
        Check(await MakeUpdater(n, Release("v1.2.0", files)).CheckAsync() is null, files);
});
await Test("Файл с верной подписью принимается", async n =>
{
    var updater = MakeUpdater(n, Release("v1.2.0"));
    var file = await updater.DownloadAsync((await updater.CheckAsync())!);
    Check(file.Hash == payloadHash && Updater.Hash(file.Path) == payloadHash, "файл не тот");
});
await Test("Подменённый exe отклоняется", n =>
{
    var changed = (byte[])payload.Clone();
    changed[1000] ^= 1;
    return Rejected(n, MakeUpdater(n, Release("v1.2.0"), changed));
});
await Test("Подпись чужим ключом отклоняется", n =>
    Rejected(n, MakeUpdater(n, Release("v1.2.0"), signature: Updater.Sign(strangerKey, new Version(1, 2, 0), payloadHash))));
await Test("Старый подписанный exe под видом новой версии отклоняется", n =>
    Rejected(n, MakeUpdater(n, Release("v1.2.0"), signature: Updater.Sign(releaseKey, new Version(1, 0, 5), payloadHash))));
await Test("Слишком большой файл и битая подпись отклоняются", async n =>
{
    await Rejected(n, MakeUpdater(n, Release("v1.2.0"), new byte[400_000]));
    await Rejected(n, MakeUpdater(n, Release("v1.2.0"), signature: "не base64"));
});
await Test("Нет интернета: понятная ошибка, а не падение", async n =>
{
    var updater = new Updater(new HttpClient(new Stub(_ => throw new HttpRequestException())), "", new Version(1, 0, 0), Path.Combine(root, n));
    var message = "";
    try { await updater.CheckAsync(); } catch (TuneException e) { message = e.Message; }
    Check(message.Contains("GitHub"), message);
});
await Test("Замена exe и откат", n =>
{
    var dir = Directory.CreateDirectory(Path.Combine(root, n)).FullName;
    var exe = Path.Combine(dir, "VoltDrop.exe");
    var fresh = Path.Combine(dir, "VoltDrop.new.exe");
    File.WriteAllText(exe, "старый");
    File.WriteAllText(fresh, "новый");
    Updater.Swap(exe, fresh);
    Check(File.ReadAllText(exe) == "новый", "не заменён");
    Updater.Rollback(exe);
    Check(File.ReadAllText(exe) == "старый", "не возвращён");
    var failed = false;
    try { Updater.Swap(exe, Path.Combine(dir, "нет такого файла")); } catch (IOException) { failed = true; }
    Check(failed && File.ReadAllText(exe) == "старый", "после сбоя замены программа пропала");
    Updater.Swap(exe, fresh);
    var blocked = false;
    try { Updater.StartVerified(exe, payloadHash, []); } catch (TuneException) { blocked = true; }
    Check(blocked, "запущен файл с другим хешем");
    Updater.CleanUp(exe, dir);
    Check(Directory.GetFiles(dir).Length == 1, "остались лишние файлы");
    return Task.CompletedTask;
});

// --- Задача планировщика и настоящий стресс-тест ---
await Test("XML задачи: вход в систему, права администратора, ключ --autostart", _ =>
{
    var xml = Autostart.BuildXml("S-1-5-21-1", @"C:\Program Files\A & B\VoltDrop.exe");
    var doc = XDocument.Parse(xml[(xml.IndexOf("?>", StringComparison.Ordinal) + 2)..]);
    XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    Check(doc.Descendants(ns + "LogonTrigger").Any(), "нет триггера");
    Check(doc.Descendants(ns + "RunLevel").Single().Value == "HighestAvailable", "нет прав");
    Check(doc.Descendants(ns + "Arguments").Single().Value == "--autostart", "нет ключа");
    return Task.CompletedTask;
});
await Test("Настоящий стресс-тест: 8 с на всех ядрах, эталон повторяется, подмена ловится", async _ =>
{
    var runner = new StressRunner();
    var phases = new List<string>();
    var first = await runner.RunAsync(4, "", phases.Add, default);
    Check(first is { Ok: true, Score: > 0 } && phases.Count == 4, $"{first.Error}, фаз {phases.Count}");
    var second = await runner.RunAsync(4, first.Reference, _ => { }, default);
    Check(second.Ok && second.Reference == first.Reference, second.Error);
    var broken = await runner.RunAsync(4, "0000000000000001-0000000000000002", _ => { }, default);
    Check(!broken.Ok && broken.Error.Contains("Ошибка"), "ошибка вычислений не замечена");
    Console.WriteLine($"       скорость {first.Score:0} и {second.Score:0} (короткий прогон), разница {Math.Abs(first.Score / second.Score - 1) * 100:0.0}%");
});

Console.WriteLine($"\nПройдено {passed}, провалено {failed}");
try { Directory.Delete(root, true); } catch (IOException) { }
return failed == 0 ? 0 : 1;

/// <summary>Вместо сети: отдаёт заранее заданные ответы.</summary>
sealed class Stub(Func<string, byte[]> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(respond(request.RequestUri!.AbsoluteUri)) });
}
