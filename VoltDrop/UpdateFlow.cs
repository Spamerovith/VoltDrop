using System.Windows;
using VoltDrop.Core;

namespace VoltDrop;

/// <summary>
/// Обновление глазами пользователя: проверка, вопрос, загрузка и перезапуск. Без согласия ничего не качает.
/// Не начинает раньше конца паузы после автозапуска и не мешает подбору. Работает в потоке интерфейса.
/// </summary>
public sealed class UpdateFlow
{
    public const string UpdatedArgument = "--updated";
    static readonly TimeSpan Interval = TimeSpan.FromHours(1), RetryInterval = TimeSpan.FromMinutes(5);

    readonly Controller _controller;
    readonly Updater _updater;
    readonly bool _canInstall, _demo;
    readonly Action _quit;
    Version? _asked;

    /// <summary>Программа только что обновилась: об этом достаточно один раз коротко сообщить.</summary>
    public bool JustUpdated { get; }
    public UpdateInfo? Available { get; private set; }
    public string Status { get; private set; } = "";
    /// <summary>Ход или ошибка установки: видно на любой вкладке.</summary>
    public string Notice { get; private set; } = "";
    public bool Busy { get; private set; }
    public bool CanInstall => _canInstall;
    public required Func<bool> IsWindowVisible { get; init; }

    public event Action? Changed;

    public UpdateFlow(Controller controller, string folder, bool canInstall, bool demo, bool updated, Action quit)
    {
        (_controller, _canInstall, _demo, _quit) = (controller, canInstall, demo, quit);
        _updater = new Updater(Updater.CreateClient(), Updater.PublicKey, Updater.CurrentVersion, folder);
        JustUpdated = updated;
        if (canInstall) Updater.CleanUp(Environment.ProcessPath!, folder);
    }

    public async Task RunAsync()
    {
        if (!_canInstall) return;
        while (true)
        {
            await WaitIdle();
            var checkedOk = true;
            if (_controller.State.CheckUpdates && !Busy)
            {
                checkedOk = await CheckAsync(manual: false);
                if (Available is { } info && info.Version != _asked)
                {
                    await WaitIdle();
                    await AskAsync();
                }
            }
            await Task.Delay(checkedOk ? Interval : RetryInterval);
        }
    }

    async Task WaitIdle()
    {
        while (_controller.Phase != AppPhase.Idle) await Task.Delay(2000);
    }

    /// <summary>false, если GitHub не ответил: тогда фоновая проверка повторится раньше обычного.</summary>
    public async Task<bool> CheckAsync(bool manual)
    {
        if (Busy) return true;
        Busy = true;
        Notice = "";
        if (manual) Status = "Проверяю обновления";
        Changed?.Invoke();
        try
        {
            Available = await _updater.CheckAsync();
            if (Available is { } info) Status = $"Доступна версия {info.Version}";
            else if (manual) Status = "Установлена последняя версия";
            return true;
        }
        catch (TuneException e)
        {
            if (manual) Status = e.Message;
            return false;
        }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    public async Task AskAsync()
    {
        if (Available is not { } info || Busy) return;
        _asked = info.Version;
        var text = $"Сейчас установлена версия {Updater.CurrentVersion}.\n\n" +
                   (info.Notes.Length > 0 ? info.Notes + "\n\n" : "") +
                   "VoltDrop перезапустится, на пару секунд вернётся сток. Профиль и настройки сохранятся.";
        var visible = IsWindowVisible();
        if (ConfirmWindow.Ask(visible ? System.Windows.Application.Current.Windows.OfType<MainWindow>().First() : null,
                $"Обновить VoltDrop до {info.Version}?", text, "Обновить", "Не сейчас"))
            await InstallAsync(info);
    }

    async Task InstallAsync(UpdateInfo info)
    {
        Busy = true;
        Notice = $"Скачиваю версию {info.Version}";
        Changed?.Invoke();
        var exe = Environment.ProcessPath!;
        try
        {
            var progress = new Progress<double>(p =>
            {
                if (!Busy) return;
                Notice = $"Скачиваю версию {info.Version}: {p * 100:0}%";
                Changed?.Invoke();
            });
            var file = await _updater.DownloadAsync(info, progress);
            if (_controller.Phase != AppPhase.Idle)
                throw new TuneException("Программа сейчас занята. Обновись, когда она закончит.");
            Updater.Swap(exe, file.Path);

            // С этого места старая версия к процессору не обращается: значения возвращены, страж снят.
            _controller.Shutdown();
            try
            {
                List<string> args = [UpdatedArgument, Environment.ProcessId.ToString()];
                if (_demo) args.Add("--demo");
                Updater.StartVerified(exe, file.Hash, args);
            }
            catch (Exception e)
            {
                Updater.Rollback(exe);
                System.Windows.MessageBox.Show($"Новая версия не запустилась, старая возвращена на место. Открой VoltDrop ещё раз.\n\n{e.Message}", "VoltDrop");
            }
            _quit();
        }
        catch (Exception e) when (e is TuneException or IOException or UnauthorizedAccessException)
        {
            Busy = false;
            Notice = e is TuneException ? e.Message : $"Не удалось заменить файл программы: {e.Message}";
            Changed?.Invoke();
        }
    }
}
