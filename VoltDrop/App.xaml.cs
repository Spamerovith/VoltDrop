using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using VoltDrop.Core;
using VoltDrop.Hardware;
using VoltDrop.Stress;
using Forms = System.Windows.Forms;

namespace VoltDrop;

public partial class App : System.Windows.Application
{
    bool _demo;
    bool _autostart;
    bool _updated;
    EventWaitHandle _show = null!;
    Controller _controller = null!;
    MainWindow _window = null!;
    Forms.NotifyIcon _tray = null!;
    RegisteredWaitHandle? _showWait;
    bool _hintShown;

    public void Configure(bool demo, bool autostart, bool updated, EventWaitHandle show) =>
        (_demo, _autostart, _updated, _show) = (demo, autostart, updated, show);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var system = SystemInfo.Read();
        IHardware hw;
        IStress stress;
        IErrorMonitor errors;
        string folder;
        if (_demo)
        {
            var sim = new SimHardware { SecondsScale = 1.0 / 60 };
            (hw, stress, errors) = (sim, sim, sim);
            folder = Path.Combine(Path.GetTempPath(), "VoltDropDemo");
        }
        else
        {
            (hw, stress, errors) = (new IntelHardware(system), new StressRunner(), new WheaMonitor());
            // Без прав администратора драйвер не откроется: окно объяснит причину, общая папка не нужна.
            folder = system.IsAdmin
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VoltDrop")
                : Path.Combine(Path.GetTempPath(), "VoltDropNoAdmin");
        }

        StateStore store;
        try { store = new StateStore(folder, !_demo && system.IsAdmin); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show($"Не удалось открыть папку состояния {folder}.\n{ex.Message}", "VoltDrop");
            Shutdown(1);
            return;
        }

        _controller = new Controller(hw, stress, errors, store, _autostart ? Limits.AutostartDelay : TimeSpan.Zero);
        var updates = new UpdateFlow(_controller, folder, system.IsAdmin || _demo, _demo, _updated, Quit)
        {
            IsWindowVisible = () => _window.IsVisible,
        };
        _window = new MainWindow(_controller, system, updates, _demo);
        _window.Closing += (_, args) =>
        {
            args.Cancel = true;
            _window.Hide();
            if (_hintShown) return;
            _hintShown = true;
            Balloon("VoltDrop работает в трее. Чтобы вернуть заводские значения и закрыть программу, нажми «Выход» в её меню.");
        };
        CreateTray();
        _controller.Notify += text => Dispatcher.BeginInvoke(() => { if (!_window.IsVisible) Balloon(text); });
        _controller.Changed += () => Dispatcher.BeginInvoke(UpdateTray);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SessionEnding += (_, _) => Quit();
        DispatcherUnhandledException += OnUnhandled;
        _showWait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);

        if (!_autostart) ShowWindow();
        _ = _controller.StartAsync();
        _ = updates.RunAsync();
    }

    void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => ShowWindow());
        menu.Items.Add("Выход", null, (_, _) => Quit());
        using var icon = GetResourceStream(new Uri("Resources/VoltDrop.ico", UriKind.Relative)).Stream;
        _tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(icon),
            Text = "VoltDrop",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) ShowWindow(); };
        _tray.BalloonTipClicked += (_, _) => ShowWindow();
    }

    void UpdateTray()
    {
        var profile = _controller.State.Profile;
        _tray.Text = _controller.Phase switch
        {
            AppPhase.Waiting => $"VoltDrop: начну через {Math.Ceiling(_controller.WaitLeft.TotalSeconds):0} с",
            AppPhase.Tuning => "VoltDrop: идёт подбор",
            _ when _controller.Applied && profile is not null => $"VoltDrop: {Text.Value(profile.Mode, profile.Value)}",
            _ => "VoltDrop: заводские значения",
        };
    }

    void Balloon(string text) => _tray.ShowBalloonTip(8000, "VoltDrop", text, Forms.ToolTipIcon.None);

    void ShowWindow()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _ = _controller.OnResumeAsync(Limits.AutostartDelay);
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Ошибка интерфейса не должна оставить процессор без присмотра: возвращаем значения и выходим.
        _controller.Shutdown();
        System.Windows.MessageBox.Show($"VoltDrop закрывается из-за ошибки.\n{e.Exception.Message}", "VoltDrop");
        e.Handled = true;
        Quit();
    }

    void Quit()
    {
        _controller.Shutdown();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _showWait?.Unregister(null);
        _tray.Visible = false;
        _tray.Dispose();
        Shutdown();
    }
}
