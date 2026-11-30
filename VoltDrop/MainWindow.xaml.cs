using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VoltDrop.Core;
using VoltDrop.Hardware;

namespace VoltDrop;

public partial class MainWindow : Window
{
    sealed record Check(string Mark, string Color, string Title, string Text);

    static readonly (string Name, int Step, int Limit, int Seconds)[] PresetValues =
    [
        ("Быстро", 15, -100, 60),
        ("Обычно", 10, -100, 180),
        ("Тщательно", 5, -100, 600),
    ];

    readonly Controller _controller;
    readonly SystemInfo _system;
    readonly UpdateFlow _updates;
    readonly bool _demo;
    readonly int _reboots;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>Переключатели точных настроек: кнопка, её значение и как прочитать текущее.</summary>
    readonly List<(RadioButton Button, int Value, Func<int> Get)> _options = [];
    readonly bool _built;
    TuneMode _mode = TuneMode.Offset;
    TuneProgress? _progress;
    DateTime _progressStart;
    string _testPhase = "";
    List<Check> _shownChecks = [];
    bool _syncing;
    bool _reading;
    bool _stopping;
    bool _autostartBusy;

    public MainWindow(Controller controller, SystemInfo system, UpdateFlow updates, bool demo)
    {
        (_controller, _system, _updates, _demo) = (controller, system, updates, demo);
        InitializeComponent();
        _reboots = demo ? 0 : SystemInfo.UnexpectedReboots(30);
        if (demo) Title = "VoltDrop: демо, железо не используется";
        CpuText.Text = system.Cpu;
        SystemText.Text = $"{system.Board} · BIOS {system.Bios} · микрокод 0x{system.Microcode:X}";
        VersionText.Text = $"VoltDrop {Updater.CurrentVersion}";

        BuildSettings();
        _built = true;
        SyncSettings();
        _controller.Changed += () => Dispatcher.BeginInvoke(Refresh);
        _controller.Progress += p => Dispatcher.BeginInvoke(() =>
        {
            (_progress, _progressStart, _testPhase) = (p, DateTime.UtcNow, "");
            Refresh();
        });
        _controller.TestPhase += p => Dispatcher.BeginInvoke(() => { _testPhase = p; Refresh(); });
        _controller.Sampled += t => Dispatcher.BeginInvoke(() => ShowTelemetry(t));
        _updates.Changed += Refresh;
        _timer.Tick += async (_, _) => await OnTimer();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _timer.Start(); else _timer.Stop();
            Refresh();
        };
        SourceInitialized += (_, _) => UseDarkTitleBar(this);
        Loaded += async (_, _) => await LoadAutostart();
        Refresh();
    }

    public static void UseDarkTitleBar(Window window)
    {
        var dark = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
    }

    // --- Вкладки ---

    void OnTab(object sender, RoutedEventArgs e)
    {
        if (!_built) return;
        Show(HomePage, HomeTab);
        Show(ChecksPage, ChecksTab);
        Show(SettingsPage, SettingsTab);
    }

    static void Show(UIElement page, RadioButton tab)
    {
        var show = tab.IsChecked == true;
        if (show && page.Visibility != Visibility.Visible && SystemParameters.ClientAreaAnimation)
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        page.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnShowChecks(object sender, RoutedEventArgs e) => ChecksTab.IsChecked = true;

    // --- Настройки ---

    void BuildSettings()
    {
        foreach (var preset in PresetValues)
        {
            var button = new RadioButton { Content = preset.Name, GroupName = "Presets", Style = (Style)FindResource("Segment") };
            button.Checked += (_, _) => Change(s => (s.StepMv, s.LimitMv, s.TestSeconds) = (preset.Step, preset.Limit, preset.Seconds));
            Presets.Children.Add(button);
        }

        var state = _controller.State;
        AddRow("Шаг", [("5 мВ", 5), ("10 мВ", 10), ("15 мВ", 15)], () => state.Settings.StepMv, (s, v) => s.StepMv = v);
        AddRow("Предел", [("−50 мВ", -50), ("−100 мВ", -100), ("−150 мВ", -150)], () => state.Settings.LimitMv, (s, v) => s.LimitMv = v);
        AddRow("Запас к результату", [("Без запаса", 0), ("10 мВ", 10), ("20 мВ", 20)], () => state.Settings.MarginMv, (s, v) => s.MarginMv = v);
        AddRow("Тест на каждом шаге", [("1 мин", 60), ("3 мин", 180), ("10 мин", 600)], () => state.Settings.TestSeconds, (s, v) => s.TestSeconds = v);
    }

    void AddRow(string label, (string Text, int Value)[] options, Func<int> get, Action<TuneSettings, int> set)
    {
        var row = SettingsGrid.RowDefinitions.Count;
        SettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Text = label, Style = (Style)FindResource("Body"), VerticalAlignment = VerticalAlignment.Center };
        // Все переключатели одной ширины: значения стоят на общих вертикалях.
        var segments = new System.Windows.Controls.Primitives.UniformGrid
        {
            Rows = 1, Columns = 3, Width = 360, Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
        };
        foreach (var (text, value) in options)
        {
            var button = new RadioButton { Content = text, GroupName = label, Style = (Style)FindResource("Segment") };
            AutomationProperties.SetName(button, $"{label}: {text}");
            button.Checked += (_, _) => Change(s => set(s, value));
            _options.Add((button, value, get));
            segments.Children.Add(button);
        }
        Grid.SetRow(caption, row);
        Grid.SetRow(segments, row);
        Grid.SetColumn(segments, 1);
        SettingsGrid.Children.Add(caption);
        SettingsGrid.Children.Add(segments);
    }

    void Change(Action<TuneSettings> change)
    {
        if (_syncing) return;
        change(_controller.State.Settings);
        _controller.SaveSettings();
        SyncSettings();
        Refresh();
    }

    /// <summary>Готовые режимы и точные параметры показывают одни и те же настройки.</summary>
    void SyncSettings()
    {
        _syncing = true;
        var s = _controller.State.Settings;
        foreach (var (button, value, get) in _options) button.IsChecked = get() == value;
        for (var i = 0; i < PresetValues.Length; i++)
        {
            var p = PresetValues[i];
            ((RadioButton)Presets.Children[i]).IsChecked = (p.Step, p.Limit, p.Seconds) == (s.StepMv, s.LimitMv, s.TestSeconds);
        }
        UpdatesSwitch.IsChecked = _controller.State.CheckUpdates;
        _syncing = false;
    }

    void OnMode(object sender, RoutedEventArgs e)
    {
        if (!_built) return;
        _mode = PowerMode.IsChecked == true ? TuneMode.Power : TuneMode.Offset;
        Refresh();
    }

    // --- Отображение ---

    async Task OnTimer()
    {
        if (_controller.Phase == AppPhase.Tuning) Refresh();
        if (_reading) return;
        _reading = true;
        try
        {
            if (await Task.Run(_controller.TryReadTelemetry) is { } t) ShowTelemetry(t);
        }
        finally { _reading = false; }
    }

    void ShowTelemetry(Telemetry t)
    {
        TempText.Text = $"{t.TempC} °C{(t.Throttling ? " · троттлинг" : "")}";
        TempText.Foreground = (Brush)FindResource(t.Throttling ? "Warning" : "TextPrimary");
        PowerText.Text = t.PowerW > 0 ? $"{t.PowerW:0} Вт" : "—";
        VidText.Text = t.Vid > 0 ? $"{t.Vid:0.000} В" : "—";
        ClockText.Text = $"{t.Ratio / 10.0:0.0} ГГц";
    }

    static Visibility If(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    void Refresh()
    {
        var phase = _controller.Phase;
        var state = _controller.State;
        var profile = state.Profile;
        var idle = phase == AppPhase.Idle && _controller.Ready;
        var tuning = phase == AppPhase.Tuning;
        if (!tuning) _stopping = false;

        // Одно самое важное сообщение, видно на любой вкладке
        var banner = phase == AppPhase.Waiting
            ? $"VoltDrop начнёт работу через {Math.Ceiling(_controller.WaitLeft.TotalSeconds):0} с. До этого процессор не трогает."
            : _updates.Notice.Length > 0 && _updates.Busy ? _updates.Notice
            : _controller.DriverError ?? state.PausedReason ?? (_controller.Message.Length > 0 ? _controller.Message : _updates.Notice);
        BannerText.Text = banner;
        Banner.Visibility = If(banner.Length > 0);
        WaitButtons.Visibility = If(phase == AppPhase.Waiting);

        if (tuning) ShowProgress(state);
        else ShowProfile(profile);
        ProgressPanel.Visibility = If(tuning);
        SetupPanel.Visibility = If(!tuning);
        SetupPanel.IsEnabled = SettingsGrid.IsEnabled = idle;

        var blocked = _mode == TuneMode.Offset ? _controller.OffsetBlocked : _controller.PowerBlocked;
        var time = Duration(TunePlan.Max(state.Settings.Sanitized(), _mode));
        PlanText.Text = idle && blocked is not null
            ? _mode == TuneMode.Offset && _controller.PowerBlocked is null
                ? $"Напряжение снизить нельзя. {blocked} Можно выбрать «Мощность»."
                : blocked
            : _mode == TuneMode.Offset
                ? $"Займёт не больше {time}, обычно меньше. ПК может зависнуть: так VoltDrop находит предел."
                : $"Займёт не больше {time}. Напряжение не меняется, снижаются лимиты мощности.";

        TuneButton.Content = tuning ? "Остановить" : profile is null ? "Начать подбор" : "Подобрать заново";
        TuneButton.IsEnabled = tuning ? !_stopping : idle && blocked is null && !_updates.Busy;
        ApplyButton.Visibility = If(profile is not null && !_controller.Applied && !tuning);
        ResetButton.Visibility = If(_controller.Applied && !tuning);
        SoftenButton.Visibility = If(profile is { Mode: TuneMode.Offset } && !tuning);
        ApplyButton.IsEnabled = ResetButton.IsEnabled = SoftenButton.IsEnabled = idle && !_updates.Busy;

        // Список меняет поток подбора, поэтому рисуем по копии.
        var steps = state.History.ToArray();
        ChartCard.Visibility = If(steps.Length > 0 || tuning);
        Chart.Update(steps, state.HistoryMode, tuning && _progress is { Planned.Ticks: > 0 } ? _progress.Value : null);

        UpdateButton.Visibility = If(_updates.Available is not null);
        UpdateButton.Content = _updates.Busy ? "Обновляю" : $"Обновить до {_updates.Available?.Version}";
        UpdateButton.IsEnabled = phase == AppPhase.Idle && !_updates.Busy;
        UpdateStatus.Text = _updates.CanInstall ? _updates.Status : "Обновления доступны только с правами администратора";
        UpdateStatus.Visibility = If(UpdateStatus.Text.Length > 0);
        CheckButton.IsEnabled = UpdateButton.IsEnabled && _updates.CanInstall;
        UpdatesSwitch.IsEnabled = phase == AppPhase.Idle && _updates.CanInstall;
        AutostartSwitch.IsEnabled = !_demo && !_autostartBusy && _system.IsAdmin;
        AutostartError.Visibility = If(AutostartError.Text.Length > 0);
        RefreshChecks(tuning);
    }

    void ShowProgress(AppState state)
    {
        if (_progress is not { } p)
        {
            (StatusText.Text, ValueText.Text, DetailText.Text, LeftText.Text) = ("Готовлюсь к подбору", "0 мВ", "", "");
            StepProgress.Value = 0;
            return;
        }
        var mode = state.Tuning?.Mode ?? _mode;
        StatusText.Text = _stopping ? "Останавливаю и возвращаю заводские значения" : p.Title;
        ValueText.Text = p.Value == 0 && mode == TuneMode.Power ? "Завод" : Text.Value(mode, p.Value);
        DetailText.Text = _testPhase;
        var elapsed = DateTime.UtcNow - _progressStart;
        if (elapsed > p.Planned) elapsed = p.Planned;
        StepProgress.Value = p.Planned > TimeSpan.Zero ? elapsed / p.Planned : 0;
        LeftText.Text = (p.Planned > TimeSpan.Zero ? $"Тест: {elapsed:m\\:ss} из {p.Planned:m\\:ss}. " : "") +
                        $"До конца подбора не больше {Duration(p.After + p.Planned - elapsed)}.";
    }

    void ShowProfile(Profile? profile)
    {
        StatusText.Text = profile is null ? "Работают заводские значения"
            : _controller.Applied ? "Профиль работает"
            : "Профиль сохранён, но не применён";
        ValueText.Text = profile is null ? "0 мВ" : Text.Value(profile.Mode, profile.Value);
        DetailText.Text = profile is null ? "" : Describe(profile);
    }

    static string Duration(TimeSpan time)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(time.TotalMinutes));
        return minutes < 60 ? $"{minutes} мин"
            : minutes % 60 == 0 ? $"{minutes / 60} ч"
            : $"{minutes / 60} ч {minutes % 60} мин";
    }

    static string Describe(Profile profile)
    {
        var parts = new List<string>();
        if (!profile.Confirmed) parts.Add("Контрольный тест не пройден.");
        if (profile.Baseline is { Score: > 0 } a && profile.Result is { Score: > 0 } b)
            parts.Add($"Под нагрузкой: {a.MaxTemp} → {b.MaxTemp} °C, {a.AvgPower:0} → {b.AvgPower:0} Вт, скорость {(b.Score / a.Score - 1) * 100:+0.0;−0.0;0}%.");
        if (profile.Reason.Length > 0) parts.Add(profile.Reason + ".");
        return string.Join(" ", parts);
    }

    /// <summary>Риски, о которых нужно узнать до начала подбора. Они повторяются в окне подтверждения.</summary>
    List<Check> Risks()
    {
        var risks = new List<Check>();
        if (_system.VminShiftRisk)
            risks.Add(new("!", "Warning", "Сначала обнови BIOS",
                $"Микрокод 0x{_system.Microcode:X} вышел раньше исправлений Intel против деградации Raptor Lake (Vmin Shift, 0x12B и новее). После обновления BIOS программный андервольт может оказаться закрыт."));
        if (_reboots >= 3)
            risks.Add(new("!", "Warning", $"Аварийных перезагрузок за 30 дней: {_reboots}",
                "Если это было не вручную и не из-за отключения света, сначала найди причину: андервольт сделает сбои чаще."));
        return risks;
    }

    void RefreshChecks(bool tuning)
    {
        var items = new List<Check>();
        if (!_demo)
        {
            items.AddRange(Risks());
            if (_system.VbsRunning)
                items.Add(new("!", "Warning", $"Включена защита Windows: VBS{(_system.HvciRunning ? " и целостность памяти" : "")}",
                    "Windows может не пускать к регистру напряжения. VoltDrop эту защиту не отключает: решать тебе, без неё Windows защищена слабее."));
        }
        if (_controller.Phase is AppPhase.Waiting or AppPhase.Starting)
            items.Add(new("…", "TextSecondary", "Драйвер ещё не открыт", "Проверка начнётся после паузы."));
        else if (_controller.DriverError is { } error)
            items.Add(new("✕", "Danger", "Нет доступа к процессору", error));
        else
        {
            items.Add(_controller.OffsetBlocked is { } offset
                ? new("✕", "Danger", "Напряжение снизить нельзя", offset)
                : new("✓", "Success", "Регистр напряжения читается", "Снижается ли напряжение на самом деле, покажет начало подбора."));
            items.Add(_controller.PowerBlocked is { } power
                ? new("✕", "Danger", "Лимиты мощности изменить нельзя", power)
                : new("✓", "Success", "Лимиты мощности доступны", "Режим «Мощность» может работать, даже если напряжение заблокировано."));
        }
        items.Add(new("i", "TextSecondary", "AC/DC Loadline и CEP меняются только в BIOS",
            "На платах MSI это пункты CPU Lite Load и IA CEP."));

        var warnings = items.Count(x => x.Color is "Warning" or "Danger");
        ChecksTab.Content = warnings > 0 ? $"Проверка ПК · {warnings}" : "Проверка ПК";
        AutomationProperties.SetName(ChecksTab, warnings > 0 ? $"Проверка ПК, предупреждений: {warnings}" : "Проверка ПК");
        RisksButton.Content = $"Предупреждения: {warnings}";
        RisksButton.Visibility = If(warnings > 0 && !tuning);

        if (items.SequenceEqual(_shownChecks)) return;
        _shownChecks = items;
        Checks.Children.Clear();
        foreach (var item in items)
        {
            var icon = new TextBlock
            {
                Text = item.Mark, Width = 24, FontWeight = FontWeights.SemiBold,
                Style = (Style)FindResource("Body"), Foreground = (Brush)FindResource(item.Color),
            };
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeights.SemiBold, Style = (Style)FindResource("Body") });
            texts.Children.Add(new TextBlock { Text = item.Text, Margin = new Thickness(0, 4, 0, 0), Style = (Style)FindResource("Secondary") });
            var row = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(texts);
            Checks.Children.Add(new Border
            {
                Style = (Style)FindResource("Card"), Padding = new Thickness(24, 16, 24, 16),
                Margin = new Thickness(0, 8, 0, 0), Child = row,
            });
        }
    }

    // --- Автозапуск ---

    async Task LoadAutostart()
    {
        if (_demo) return;
        await AutostartWork(() =>
        {
            var enabled = Autostart.IsEnabled();
            if (enabled && _system.IsAdmin) Autostart.InstallCopy();
            return enabled;
        });
    }

    async void OnAutostart(object sender, RoutedEventArgs e)
    {
        var enable = AutostartSwitch.IsChecked == true;
        await AutostartWork(() =>
        {
            if (enable) Autostart.Enable(); else Autostart.Disable();
            return enable;
        });
    }

    async Task AutostartWork(Func<bool> work)
    {
        _autostartBusy = true;
        AutostartError.Text = "";
        Refresh();
        try { AutostartSwitch.IsChecked = await Task.Run(work); }
        catch (Exception e) when (e is TuneException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AutostartError.Text = e.Message;
            try { AutostartSwitch.IsChecked = await Task.Run(Autostart.IsEnabled); }
            catch (System.ComponentModel.Win32Exception) { AutostartSwitch.IsChecked = false; }
        }
        _autostartBusy = false;
        Refresh();
    }

    // --- Обновления ---

    void OnUpdatesSwitch(object sender, RoutedEventArgs e)
    {
        _controller.State.CheckUpdates = UpdatesSwitch.IsChecked == true;
        _controller.SaveSettings();
    }

    async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        await _updates.CheckAsync(manual: true);
        await _updates.AskAsync();
    }

    async void OnUpdate(object sender, RoutedEventArgs e) => await _updates.AskAsync();

    // --- Действия ---

    async void OnTune(object sender, RoutedEventArgs e)
    {
        if (_controller.Phase == AppPhase.Tuning)
        {
            _stopping = true;
            _controller.StopTuning();
            Refresh();
            return;
        }
        if (!_demo && _mode == TuneMode.Offset && !ConfirmWindow.Ask(this, "Начать подбор?",
                string.Concat(Risks().Select(r => $"⚠ {r.Title}. {r.Text}\n\n")) +
                "Во время подбора ПК может зависнуть или перезагрузиться: так VoltDrop находит предел. Сохрани файлы и закрой остальные программы.\n\n" +
                "Если ПК завис, перезагрузи его кнопкой. При следующем запуске VoltDrop выберет последнее стабильное значение.",
                "Начать", "Отмена"))
            return;

        _progress = null;
        SetThreadExecutionState(0x80000001); // не засыпать во время подбора
        try { await _controller.TuneAsync(_mode); }
        finally { SetThreadExecutionState(0x80000000); }
    }

    async void OnApply(object sender, RoutedEventArgs e) => await _controller.ApplyAsync();
    async void OnReset(object sender, RoutedEventArgs e) => await _controller.ResetAsync();
    async void OnSoften(object sender, RoutedEventArgs e) => await _controller.SoftenAsync();
    void OnWaitNow(object sender, RoutedEventArgs e) => _controller.FinishWaiting(true);
    void OnWaitSkip(object sender, RoutedEventArgs e) => _controller.FinishWaiting(false);

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
