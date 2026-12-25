using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

internal sealed record OnboardingActions(Action Preferences, Action ClassIsland, Action Recording, Action Shortcuts,
    Action Classroom, Action ExamAware, Action School, Action Noise, Action SecRandom);

public partial class OnboardingWindow : Window
{
    private readonly string _endpoint;
    private readonly Action<OnboardingState> _save;
    private readonly Action _preferences, _classIsland, _recording, _shortcuts;
    private readonly OnboardingActions _actions;
    private readonly NpepConnectionSession _schoolConnection;
    private readonly Action<bool> _finish;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private SchoolClockTracker _clock = new();
    private OnboardingState _state;
    private bool _closing, _clockBusy, _probeBusy, _connected, _scheduleReady, _preferencesReadable, _clockValidationFailed;
    private DateOnly? _confirmedDate;
    private Guid _bridgeInstance;
    private long _epoch;
    private int _workspaceVisit;
    internal bool Finished { get; private set; }
    private bool _schoolPresetRead;
    private string? _checkedDevices;
    private bool _schoolAdvanceBusy, _deviceAdvanceBusy, _deviceReadinessFailed;

    internal OnboardingWindow(string endpoint, OnboardingState state, Action<OnboardingState> save, NpepConnectionSession schoolConnection,
        OnboardingActions actions, Action<bool> finish, string? initialError)
    {
        _endpoint = endpoint; _save = save; _actions = actions; _schoolConnection = schoolConnection;
        _preferences = actions.Preferences; _classIsland = actions.ClassIsland;
        _recording = actions.Recording; _shortcuts = actions.Shortcuts; _finish = finish;
        // Rechecking starts a new walkthrough only on the user's explicit open action.
        _state = state.Completed ? new(Features: state.Features) : state;
        InitializeComponent();
        DesktopDialogSizing.Attach(this, endpoint);
        SchoolConnection.Bind(schoolConnection);
        StudyDevices.Bind(endpoint);
        _schoolConnection.PropertyChanged += PreparationStatusChanged;
        StudyDevices.StatusChanged += PreparationStatusChanged;
        StudyDevices.StatusChanged += ClearDeviceReadinessError;
        UseShortcuts.IsChecked = state.Features.HasFlag(OnboardingFeatures.Shortcuts);
        UseTouch.IsChecked = state.Features.HasFlag(OnboardingFeatures.Touch);
        UseRecording.IsChecked = state.Features.HasFlag(OnboardingFeatures.Recording);
        UseAutomatic.IsChecked = state.Features.HasFlag(OnboardingFeatures.Automatic);
        UseClassroom.IsChecked = state.Features.HasFlag(OnboardingFeatures.Classroom);
        UseSchool.IsChecked = state.Features.HasFlag(OnboardingFeatures.School);
        UseNoise.IsChecked = state.Features.HasFlag(OnboardingFeatures.Noise);
        UseSecRandom.IsChecked = state.Features.HasFlag(OnboardingFeatures.SecRandom);
        ConfirmClock.Checked += (_, _) =>
        {
            _confirmedDate = _clock.Read(_elapsed.Elapsed).Now is { } now ? DateOnly.FromDateTime(now.Date) : null;
            if (_clockValidationFailed) { ErrorText.Text = ""; _clockValidationFailed = false; }
        };
        _timer.Tick += async (_, _) => { if (_state.Step == "classisland") await CheckClockAsync(); };
        Loaded += (_, _) => { if (!WorkspacePanel.Embedded(this)) _timer.Start(); };
        Activated += (_, _) => RefreshCurrentStep();
        Closing += (_, e) =>
        {
            if (!_closing && !Persist(CurrentChoices() with { Deferred = true })) e.Cancel = true;
        };
        Closed += (_, _) => { _timer.Stop(); _lifetime.Cancel(); _schoolConnection.PropertyChanged -= PreparationStatusChanged; StudyDevices.StatusChanged -= PreparationStatusChanged; StudyDevices.StatusChanged -= ClearDeviceReadinessError; StudyDevices.CancelPending(); };
        Render();
        ErrorText.Text = initialError ?? "";
        LeaveWithoutSave.Visibility = initialError is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void WorkspaceVisibilityChanged(bool visible)
    {
        if (_closing || _lifetime.IsCancellationRequested) return;
        if (!visible)
        {
            _workspaceVisit++;
            _timer.Stop();
            return;
        }
        OnboardingRoot.Margin = new Thickness(4, 0, 4, 0);
        _timer.Start();
        RefreshCurrentStep();
    }

    private void RefreshCurrentStep()
    {
        if (_state.Step == "preferences") RefreshPreferences();
        if (_state.Step is "classroom" or "noise" or "secrandom") _ = RefreshPreparationAsync();
        if (_state.Step == "school") _ = _schoolConnection.RefreshAsync();
        if (_state.Step == "classisland") _ = CheckClockAsync();
    }

    public void Shutdown()
    {
        if (!_closing) Persist(CurrentChoices() with { Deferred = true });
        _closing = true; Close();
    }

    private OnboardingState CurrentChoices()
    {
        if (_state.Step != "welcome") return _state;
        var features = (UseShortcuts.IsChecked == true ? OnboardingFeatures.Shortcuts : 0) |
            (UseTouch.IsChecked == true ? OnboardingFeatures.Touch : 0) |
            (UseRecording.IsChecked == true ? OnboardingFeatures.Recording : 0) |
            (UseAutomatic.IsChecked == true ? OnboardingFeatures.Automatic : 0) |
            (UseClassroom.IsChecked == true ? OnboardingFeatures.Classroom : 0) |
            (UseSchool.IsChecked == true ? OnboardingFeatures.School : 0) |
            (UseNoise.IsChecked == true ? OnboardingFeatures.Noise : 0) |
            (UseSecRandom.IsChecked == true ? OnboardingFeatures.SecRandom : 0);
        return features == _state.Features ? _state : _state.Select(features);
    }

    private bool Persist(OnboardingState next)
    {
        try { _save(next); _state = next; ErrorText.Text = ""; LeaveWithoutSave.Visibility = Visibility.Collapsed; return true; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { ErrorText.Text = "进度未保存，本步未完成。请检查配置目录权限后重试，也可以不保存并关闭引导。"; LeaveWithoutSave.Visibility = Visibility.Visible; return false; }
    }

    private static string Label(string step) => step switch
    {
        "welcome" => "选择用途", "preferences" => "使用偏好", "secrandom" => "配置课堂点名", "classisland" => "连接学校时间",
        "recording" => "录制准备", "classroom" => "准备考试环境", "school" => "连接学校",
        "noise" => "准备自习设备", _ => "核对准备情况"
    };

    private void RefreshProgress(OnboardingState state)
    {
        int current = Array.IndexOf(state.Steps, state.Step);
        SetupHeading.Text = state.Step == "welcome" ? "你想使用哪些课堂工具？" : "设置课堂工具";
        ProgressText.Text = $"第 {current + 1} / {state.Steps.Length} 步";
        string[] stages = state.Steps.Any(s => s is not ("welcome" or "preferences" or "review"))
            ? ["选择用途", "基本偏好", "准备功能", "核对设置"] : ["选择用途", "基本偏好", "核对设置"];
        int stage = state.Step switch { "welcome" => 0, "preferences" => 1, "review" => stages.Length - 1, _ => 2 };
        StepList.ItemsSource = stages.Select((title, index) => new
        {
            Title = title,
            Past = index < stage,
            Current = index == stage
        }).ToArray();
    }
    private void ChoicesChanged(object sender, RoutedEventArgs e)
    {
        if (OnboardingRoot.IsLoaded && _state.Step == "welcome") RefreshProgress(CurrentChoices());
    }

    private void ClearDeviceReadinessError(object? sender, EventArgs e)
    {
        if (_state.Step != "noise" || !_deviceReadinessFailed) return;
        ErrorText.Text = "";
        _deviceReadinessFailed = false;
    }

    private string ReviewStatus(string step)
    {
        if (step == "school" && _schoolConnection.HasPendingApplication) return _schoolConnection.Title;
        if ((_state.Skipped ?? []).Contains(step)) return step == "school" ? "稍后继续 · " + _schoolConnection.Title : "已跳过，待配置";
        if (!(_state.Reviewed ?? []).Contains(step)) return "尚待处理";
        return step switch
        {
            "preferences" => "已查看，使用现有设置",
            "school" => _schoolConnection.Title,
            "classroom" => "已查看准备说明；配置以管理页实时状态为准",
            "noise" => _checkedDevices is null ? "此前已核对，可返回设备页重新确认。" :
                $"上次核对：{_checkedDevices} · 输入电平待实测",
            "secrandom" => "已保存程序位置；接口和名单请在点名页检查",
            _ => "本次已检查（非持续状态）"
        };
    }

    private void Render()
    {
        if (_state.Step == "noise") _checkedDevices = null;
        _deviceReadinessFailed = false;
        foreach (var (panel, step) in new[] { (WelcomePage, "welcome"), (PreferencesPage, "preferences"),
            (ClassIslandPage, "classisland"), (RecordingPage, "recording"), (ClassroomPage, "classroom"),
            (SchoolPage, "school"), (NoisePage, "noise"), (SecRandomPage, "secrandom"), (ReviewPage, "review") })
            panel.Visibility = _state.Step == step ? Visibility.Visible : Visibility.Collapsed;
        StepSurface.Tag = _state.Step;
        StepTitle.Text = Label(_state.Step);
        StepTitle.Visibility = _state.Step == "welcome" ? Visibility.Collapsed : Visibility.Visible;
        StepSubtitle.Text = _state.Step switch {
            "preferences" => "核对常用偏好，默认设置也可以直接保留。",
            "noise" => "选择并保存麦克风。摄像头、实测与校准可以稍后准备。",
            "review" => "检查已保存的内容和待办项，完成后进入工作台。",
            _ => "" };
        StepSubtitle.Visibility = StepSubtitle.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PageScroll.ScrollToTop();
        RefreshProgress(_state);
        BackButton.Visibility = _state.Step == "welcome" ? Visibility.Hidden : Visibility.Visible;
        SkipButton.Visibility = _state.Step is "welcome" or "review" ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = _state.Step switch
        {
            "welcome" => "开始设置", "review" => "完成并开始使用",
            "classroom" => "已了解，下一步", "noise" => "核对设备并继续", _ => "下一步"
        };
        ShortcutHelp.Visibility = _state.Features.HasFlag(OnboardingFeatures.Shortcuts) ? Visibility.Visible : Visibility.Collapsed;
        TouchHelp.Visibility = _state.Features.HasFlag(OnboardingFeatures.Touch) ? Visibility.Visible : Visibility.Collapsed;
        if (_state.Step is "classroom" or "noise" or "secrandom") _ = RefreshPreparationAsync();
        if (_state.Step == "school")
        {
            if (!_schoolPresetRead)
            {
                _schoolPresetRead = true;
                // An isolated debug or test pipe must not import the installed user's draft.
                if (StringComparer.Ordinal.Equals(_endpoint, PipeEndpoint.DefaultName))
                    _schoolConnection.OfferSchoolAccessPreset(SchoolAccessPreset.ReadForOnboarding());
            }
            _ = _schoolConnection.RefreshAsync();
        }
        if (_state.Step == "preferences") RefreshPreferences();
        if (_state.Step == "classisland")
        {
            _clock = new(); _connected = false; _scheduleReady = false;
            ConfirmClock.IsChecked = false; ConfirmClock.IsEnabled = false;
            _ = CheckClockAsync();
        }
        if (_state.Step == "recording")
        { RecordingText.Text = "请检查已保存的设置；检查不会开始采集。"; }
        if (_state.Step == "review")
        {
            RefreshReviewItems();
            if (_reviewFocus is { } returnTo)
            {
                _reviewFocus = null;
                ReviewItems.UpdateLayout();
                if (returnTo.IsVisible) returnTo.Focus();
            }
            FinishHint.Text = _state.Features.HasFlag(OnboardingFeatures.Automatic)
                ? "下一步打开自动录课计划。安排每周或指定日期的录课，核对学校时间后再开启自动录课；试运行只作模拟。完成引导本身不会开启录制。"
                : "完成后保留主窗口，可从课堂工作台打开常用工具，或展开侧边栏。尚未配置的功能可以稍后继续。";
        }
    }

    private void RefreshPreferences()
    {
        try
        {
            var settings = new StartupPreferencesStore(StartupPreferencesStore.PathFor(_endpoint)).Read();
            _preferencesReadable = true;
            PreferencesText.Text = $"随 Windows 登录启动时，{(settings.EdgeOnlyAtLogin ? "仅显示屏边入口" : "显示主窗口")}；启动时{(settings.EnableTouchOnLaunch ? "开启" : "不开启")}触摸辅助。\n屏边位置和登录启动开关可在「设备与连接」的「常规」中查看。";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _preferencesReadable = false; PreferencesText.Text = "现有偏好无法读取，请在偏好页查看提示。可暂时跳过此项。"; }
    }

    private async void NextClicked(object sender, RoutedEventArgs e)
    {
        if (_schoolAdvanceBusy || _deviceAdvanceBusy || _lifetime.IsCancellationRequested) return;
        int visitId = _workspaceVisit;
        ErrorText.Text = "";
        if (_state.Step == "secrandom")
        {
            if (!await CheckSecRandomPreparationAsync()) return;
        }
        if (_state.Step == "preferences")
        {
            RefreshPreferences();
            if (!_preferencesReadable) { ErrorText.Text = "现有偏好无法读取，请先处理或跳过此项。"; return; }
        }
        if (_state.Step == "classisland")
        {
            if (!_connected || !_scheduleReady || !_clock.Read(_elapsed.Elapsed).CanStart || ConfirmClock.IsChecked != true)
            { _clockValidationFailed = true; ErrorText.Text = "请先检查 ClassIsland、时间桥接插件和课表，再核对学校日期与铃声。也可跳过此项。"; return; }
        }
        if (_state.Step == "recording")
        {
            // Always re-read/probe on navigation: settings or devices may have changed since the last check.
            if (!await CheckRecordingAsync()) return;
        }
        if (_state.Step == "noise")
        {
            var visit = _state; _deviceAdvanceBusy = true;
            NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = false;
            bool ready;
            try { ready = await StudyDevices.CheckReadyAsync(); }
            finally { _deviceAdvanceBusy = false; NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = true; }
            if (_lifetime.IsCancellationRequested || !ReferenceEquals(visit, _state)) return;
            if (!ready)
            {
                _deviceReadinessFailed = true;
                ErrorText.Text = StudyDevices.ReadinessHint;
                return;
            }
            _checkedDevices = StudyDevices.CheckedDeviceNames();
        }
        if (_state.Step == "school")
        {
            var before = _state;
            _schoolAdvanceBusy = true;
            NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = false;
            bool refreshed;
            try { refreshed = await _schoolConnection.RefreshAsync(); }
            finally
            {
                _schoolAdvanceBusy = false;
                NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = true;
            }
            if (_lifetime.IsCancellationRequested || !ReferenceEquals(before, _state)) return;
            if (!refreshed)
            {
                ErrorText.Text = "连接状态正在刷新或后台暂不可用，请稍后重试；也可以跳过此项。";
                return;
            }
            if (!_schoolConnection.CanFinish)
            {
                ErrorText.Text = "请完成配对并在本机确认归属。跳过此项或退出设置都会保留申请。";
                return;
            }
        }
        if (_lifetime.IsCancellationRequested || visitId != _workspaceVisit) return;
        var next = AdvancePreparation(false);
        if (!Persist(next)) return;
        _returnToReview = false;
        if (next.Completed)
        { Finished = true; _closing = true; Close(); _finish(next.Features.HasFlag(OnboardingFeatures.Automatic)); }
        else Render();
    }
    private void BackClicked(object sender, RoutedEventArgs e) {
        var next = _returnToReview ? _state with { Step = "review" } : CurrentChoices().Back();
        if (Persist(next)) { _returnToReview = false; Render(); }
    }
    private void SkipClicked(object sender, RoutedEventArgs e) { if (Persist(AdvancePreparation(true))) { _returnToReview = false; Render(); } }
    private void LaterClicked(object sender, RoutedEventArgs e) => Close();
    private void LeaveWithoutSaveClicked(object sender, RoutedEventArgs e) { _closing = true; Close(); }
    private void PreferencesClicked(object sender, RoutedEventArgs e) => _preferences();
    private void ClassIslandClicked(object sender, RoutedEventArgs e) => _classIsland();
    private void RecordingClicked(object sender, RoutedEventArgs e) => _recording();
    private void ShortcutsClicked(object sender, RoutedEventArgs e) => _shortcuts();

    private async Task<HostResponse> RequestAsync(string capability)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        return await HostClient.RequestAsync(_endpoint, new HostRequest(Protocol.Version, Guid.NewGuid(), capability, TimeoutMs: 1500), deadline.Token);
    }

    private async Task CheckClockAsync()
    {
        var visit = _state;
        bool CurrentVisit() => !_lifetime.IsCancellationRequested && ReferenceEquals(visit, _state);
        if (_clockBusy || _lifetime.IsCancellationRequested || visit.Step != "classisland") return;
        _clockBusy = true;
        try
        {
            var config = await RequestAsync("classisland.config.get");
            if (!CurrentVisit()) return;
            string? path = config.Launch?.Settings.ExecutablePath;
            PathText.Text = config.Outcome != "Succeeded" || config.Launch?.StorageWarning is not null ? "程序路径：暂时无法读取配置"
                : string.IsNullOrWhiteSpace(path) ? "程序路径：尚未保存。ClassIsland 已连接时可继续。保存路径后可从这里启动 ClassIsland。"
                : File.Exists(path) ? "程序路径：文件存在 · " + path : "程序路径：文件不存在，请重新选择";
            var connection = await RequestAsync("classisland.status");
            if (!CurrentVisit()) return;
            _connected = connection.Outcome == "Succeeded" && connection.Status is not null;
            ConnectionText.Text = _connected ? "ClassIsland：已连接" : "ClassIsland 未连接，请检查程序是否已启动。";
            var start = _elapsed.Elapsed;
            var response = await RequestAsync("classisland.school-clock");
            if (!CurrentVisit()) return;
            var frame = response.SchoolClock ?? SchoolClockFrame.Unavailable("尚未取得桥接时间");
            _clock.Accept(frame, _elapsed.Elapsed, (_elapsed.Elapsed - start).TotalMilliseconds);
            var reading = _clock.Read(_elapsed.Elapsed);
            _scheduleReady = frame.Schedule is { ClockVerified: true, Enabled: true } schedule &&
                frame.SchoolNow is { } schoolNow && schedule.Date == DateOnly.FromDateTime(schoolNow.Date);
            bool ready = _connected && reading.Fresh && (reading.CanStart || reading.DateNeedsReview) && _scheduleReady;
            if (!ready || _bridgeInstance != frame.BridgeInstanceId || _epoch != frame.Epoch ||
                _confirmedDate is { } date && reading.Now is { } now && date != DateOnly.FromDateTime(now.Date)) ConfirmClock.IsChecked = false;
            _bridgeInstance = frame.BridgeInstanceId; _epoch = frame.Epoch;
            ConfirmClock.IsEnabled = ready;
            if (ConfirmClock.IsChecked == true && reading.DateNeedsReview) _clock.ConfirmDate();
            BridgeText.Text = ClassIslandBridgeInspection.Describe(path, response.Outcome == "Succeeded" ? response.SchoolClock : null, (_elapsed.Elapsed - start).TotalMilliseconds) +
                (_scheduleReady ? "\n课表已就绪" : "\n课表未就绪，请检查是否加载并启用");
            ClockText.Text = reading.Fresh ? $"学校时间：{reading.Now:yyyy-MM-dd HH:mm:ss}\n{reading.Message}" : "学校时间：暂不可用；" + reading.Message;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!CurrentVisit()) return;
            _connected = false; _scheduleReady = false; _clock.Unavailable("连接失败，等待重新检查", _elapsed.Elapsed);
            ConfirmClock.IsChecked = false; ConfirmClock.IsEnabled = false;
            ConnectionText.Text = "暂时无法检查 ClassIsland，请确认后台和 ClassIsland 已启动。";
            BridgeText.Text = "桥接：尚未确认"; ClockText.Text = "学校时间：暂不可用";
        }
        finally
        {
            _clockBusy = false;
            // Re-entering this step requires a complete fresh check, including after an old read fails.
            if (!_lifetime.IsCancellationRequested && !ReferenceEquals(visit, _state) && _state.Step == "classisland")
                _ = CheckClockAsync();
        }
    }

    private async void CheckRecordingClicked(object sender, RoutedEventArgs e) => await CheckRecordingAsync();
    private async Task<bool> CheckRecordingAsync()
    {
        if (_probeBusy || _lifetime.IsCancellationRequested) return false;
        _probeBusy = true; NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = CheckRecordingButton.IsEnabled = false;
        RecordingText.Text = "正在检查设备与保存目录，不会开始录制…";
        try
        {
            var options = RecordingWindow.ReadSavedOptions(_endpoint) ?? throw new InvalidDataException("请先在录课中心保存录制设置。");
            var environment = await RecordingClient.ProbeAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!environment.Ready) throw new InvalidDataException(environment.Error ?? "录制环境未就绪。");
            if (!environment.Displays.Any(d => d.Id == options.Display)) throw new InvalidDataException("保存的屏幕已不可用，请重新选择。");
            if (options.SystemAudio && !environment.Speakers.Any(d => options.SpeakerId == "default" || d.Id == options.SpeakerId))
                throw new InvalidDataException("保存的系统声音设备不可用，请连接设备或取消该音源。");
            if (options.Microphone && !environment.Microphones.Any(d => options.MicrophoneId == "default" || d.Id == options.MicrophoneId))
                throw new InvalidDataException("保存的麦克风不可用，请连接设备或取消该音源。");
            if (RecordingWindow.ReadSavedOptions(_endpoint) != options) throw new InvalidDataException("录制设置刚刚发生变化，请重新检查。");
            long? available = await Task.Run(() => RecordingStorage.CheckWritableDirectory(options.OutputDirectory), _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            string storageStatus = available.HasValue ? "保存目录可写" : "网络目录可写 · 无法获取剩余空间，请确认容量后继续";
            RecordingText.Text = $"检查通过：屏幕可用，{storageStatus}。\n{options.MaximumHeight}p · {options.FramesPerSecond} fps · 系统声音{(options.SystemAudio ? "已选" : "关闭")} · 麦克风{(options.Microphone ? "已选" : "关闭")}\n保存到：{options.OutputDirectory}\n设备枚举通过；实际画面与声音请通过试录回放确认。";
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { RecordingText.Text = "尚未准备好：" + (error is OperationCanceledException ? "检查已取消。" : error.Message); return false; }
        finally
        { _probeBusy = false; NextButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = CheckRecordingButton.IsEnabled = true; }
    }
}
