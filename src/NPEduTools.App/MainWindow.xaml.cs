using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using NPEduTools.Contracts;
using Forms = System.Windows.Forms;

namespace NPEduTools.App;

public partial class MainWindow : Window
{
    private readonly string _pipe;
    internal string PipeName => _pipe;
    private readonly string? _upstream;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StatusViewModel _model = new();
    private Task? _watch;
    private Task? _management;
    private long _configurationRevision;
    private long? _classIslandPathDraftRevision;
    private string? _savedPath;
    private bool _configurationLoaded;
    private bool _hasReadLaunchConfiguration;
    private long _launchUiGeneration;
    private bool _actionInProgress;
    private Guid? _pendingStartId;
    private Guid? _hostStream;
    private Task? _touchPoll;
    private TouchAssistState? _touchState;
    private long _touchUiGeneration;
    private bool _touchBusy, _updatingTouch, _exitBusy, _exiting, _entryHint;
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayPause;
    private QuickAccessWindow? _quick;

    public MainWindow(string pipe, string? upstream)
        : this(pipe, upstream, initializeServices: true) { }
    internal MainWindow(string pipe, string? upstream, bool initializeServices)
    {
        _pipe = pipe;
        _upstream = upstream;
        InitializeComponent();
        InitializeNotificationWorkspace();
        InitializeDensity(initializeServices);
        InitializeStudyWorkspace();
        InitializeExitVerification();
        InitializeBridgeClock();
        _homeRecoveryExpiry.Tick += (_, _) => RefreshHomeHomeworkAction();
        Closed += (_, _) => _homeRecoveryExpiry.Stop();
        ExecutablePathBox.TextChanged += (_, _) => RefreshPathEditor();
        StateChanged += (_, _) => UpdateExamAwareWindowState();
        Closed += (_, _) => ShutdownExitWarning();
        DataContext = _model;
        HomePage.IsVisibleChanged += GuardSurfaceVisibilityChanged;
        GuardSettingsPanel.IsVisibleChanged += GuardSurfaceVisibilityChanged;
        GuardPermissionPanel.IsVisibleChanged += (_, _) => ClearGuardPermissions();
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClearWebsiteGuard(); };
        if (initializeServices)
        {
            InitializeNpepConnection();
            InitializeOnboarding();
            InitializeTray();
            InitializeStartupPreferences();
            InitializeShortcuts();
            InitializeRecording();
            Activated += (_, _) => { RefreshLoginStartup(); RefreshToday(); };
        }
        RefreshToday();
        Closing += (_, e) =>
        {
            if (_timedExitActive && !_exiting && !_lifetime.IsCancellationRequested) { e.Cancel = true; return; }
            if (_exiting || !initializeServices) return;
            e.Cancel = true;
            HideToEdge();
        };
        Closed += (_, _) => { _lifetime.Cancel(); CloseWorkspaceCalibration(); _noiseWindow?.Shutdown(); _studyMonitoringWindow?.Shutdown(); _scheduledNoiseWindow?.Shutdown(); _scheduledNoiseWindow = null; _studyWindow?.Shutdown();_manualStudyWindow?.Shutdown(); _studyWindow = null; _studyReportWindow?.Shutdown(); _studyReportWindow = null; _schoolNotification?.Shutdown(); _notificationPreview?.Shutdown(); _onboardingWindow?.Shutdown(); _quick?.Shutdown(); _tray?.Dispose(); _trayIcon?.Dispose(); _recordingWindow?.Shutdown(); _autoRecordingWindow?.Shutdown(); _examAwareWindow?.Shutdown(); _secRandomWindow?.Shutdown(); _recording?.Detach(); };
        _model.PropertyChanged += (_, _) =>
        {
            // After success, the next live snapshot owns the quick panel status again.
            if (_launchSucceeded && !_actionInProgress && _unifiedVerification is null) _launchMessage = null;
            UpdateGuardConnection();
            if (_model.HostConnected == false) ClearGuardReadings();
            RefreshQuick();
        };
    }

    private async Task WatchAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Reconnect only. Process recovery belongs to the independent, bounded guard.
                await foreach (var snapshot in HostClient.WatchAsync(_pipe, token))
                {
                    if (snapshot.Outcome == "Stopped")
                    {
                        _model.Disconnected(snapshot.Message);
                        _lifetime.Cancel();
                        RefreshClassroomGuard();
                        ShowClassroomModeState(null);
                        _touchState = null;
                        TouchStatusText.Text = "后台已停止，请退出后重新打开。";
                        RefreshTouchControls();
                        return;
                    }
                    if (_hostStream != snapshot.StreamId)
                    {
                        ResetGuardContext();
                        _hostStream = snapshot.StreamId;
                        _launchUiGeneration++;
                        _configurationLoaded = false;
                    }
                    _model.Apply(snapshot);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or TimeoutException or
                OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                ShowClassroomModeState(null);
                _model.Disconnected(ex switch
                {
                    FileNotFoundException => "缺少后台程序。请联系管理员，用完整安装包修复。",
                    UnauthorizedAccessException => "连接被拒绝，请检查当前用户与进程权限。",
                    InvalidDataException or JsonException => "后台协议不兼容，请关闭旧版后台后重新打开。",
                    _ => "后台未连接，正在重试连接；若未自动恢复，请检查故障后重新打开应用。"
                });
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void EnsureHostStarted()
    {
        if (_exitBusy) return;
        // Mutex existence prevents duplicate starts when a Host is healthy, starting, or incompatible.
        if (Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var instance))
        {
            instance.Dispose();
            return;
        }
        string executable = Path.Combine(AppContext.BaseDirectory, "Host", "NPEduTools.Host.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Host bundle is missing.");
        new NPEduTools.Core.GuardTasks(AppContext.BaseDirectory, _pipe, _upstream).Run("Host");
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void InitializeTray()
    {
        try
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 NPEduTools", null, (_, _) => Dispatcher.Invoke(RestoreWindow));
            _trayShowSidebar = new Forms.ToolStripMenuItem("显示屏边入口") { Available = false };
            _trayShowSidebar.Click += (_, _) => Dispatcher.Invoke(ShowSidebarFromTray);
            menu.Items.Add(_trayShowSidebar);
            _trayPause = new Forms.ToolStripMenuItem("暂停触摸辅助") { Enabled = false };
            _trayPause.Click += (_, _) => Dispatcher.Invoke(() => TouchPauseClicked(this, new RoutedEventArgs()));
            menu.Items.Add(_trayPause);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出后台…", null, (_, _) => Dispatcher.Invoke(() => StopClicked(this, new RoutedEventArgs())));
            using var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/npedutools.ico")).Stream;
            using var source = new System.Drawing.Icon(resource, Forms.SystemInformation.SmallIconSize);
            _trayIcon = (System.Drawing.Icon)source.Clone();
            _tray = new Forms.NotifyIcon { Text = "NPEduTools", Icon = _trayIcon, ContextMenuStrip = menu, Visible = true };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Dispatcher.Invoke(RestoreWindow); };
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _tray?.Dispose(); _tray = null; _trayIcon?.Dispose(); _trayIcon = null;
            HomeMessage.Text = "托盘不可用，仍可通过屏幕侧边入口操作。";
        }
    }

    public void RestoreWindow()
    {
        _quick?.Collapse(false);
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    private void ShowSettings()
    {
        if (NpepSettingsPanel.Visibility == Visibility.Visible || GuardSettingsPanel.Visibility == Visibility.Visible)
            SelectSettingsCategory("General");
        SelectPage(true);
        if (ConnectionsSettingsPanel.Visibility == Visibility.Visible) _ = RefreshAdminAsync();
        RestoreWindow();
    }
    private void HomeNavClicked(object sender, RoutedEventArgs e) => SelectPage(false);
    private void SettingsNavClicked(object sender, RoutedEventArgs e) => ShowSettings();
    private void SelectPage(bool settings) => SelectPageCore(settings);
    private void SelectPageCore(bool settings, bool keepCalibration = false)
    {
        DismissWorkspaceActions();
        HideSetupPages();
        HideStudyWorkspace(keepCalibration);
        HideRecordingWorkspace();
        HideExamAwareWorkspace();
        HideSecRandomWorkspace();
        HideClassroomModeWorkspace();
        AboutPageView.Visibility = Visibility.Collapsed;
        AboutNav.Tag = null;
        if (!settings) PageBreadcrumb.Text = "主页";
        ShortcutPage.Visibility = Visibility.Collapsed;
        ShortcutNav.Tag = null;
        HomePage.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        if (!settings) HideNotificationWorkspace();
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        HomeNav.Tag = settings ? null : "active";
        UpdateSettingsNavigation();
    }
    private void RefreshToday() => TodayText.Text = HomeDate(DateTime.Today, _workspaceSchool);

    internal static string HomeDate(DateTime local, StudyHostState? state)
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        string today = local.ToString("M月d日 dddd", culture);
        if (state is not { ClockReady: true, SchoolNow: { } now })
            return $"学校时间待确认\n本机日期 {today}";

        // SchoolNow is already a wall clock. Converting its offset would change the school day.
        if (state.ClockSource == "Windows" || now.Date == local.Date) return today;
        string format = now.Year == local.Year ? "M月d日 dddd" : "yyyy年M月d日";
        return $"学校日期 {now.ToString(format, culture)}\n本机日期 {local.ToString(format, culture)}";
    }
    private void OpenQuickClicked(object sender, RoutedEventArgs e)
    {
        if (_quick is not { } sidebar) return;
        if (sidebar.ManuallyHidden && !SetSidebarHidden(false))
        {
            SetOpenQuickFeedback(SidebarVisibilityHint.Text);
            return;
        }
        if (!sidebar.CanShowEntry)
        {
            SetOpenQuickFeedback(_quickAvoidanceReason ?? "屏边入口暂时避让，结束后可打开。", tracksAvoidance: true);
            return;
        }
        SetOpenQuickFeedback(null);
        Hide();
        sidebar.OpenPanel();
    }
    private void MinimizeClicked(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeRestoreClicked(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CollapseToSideRailClicked(object sender, RoutedEventArgs e) => HideToEdge();
    private void DockLeftClicked(object sender, RoutedEventArgs e) => _quick?.SetSide(true);
    private void DockRightClicked(object sender, RoutedEventArgs e) => _quick?.SetSide(false);
    private void SyncDockSide(bool leftSide)
    {
        DockLeft.IsChecked = leftSide;
        DockRight.IsChecked = !leftSide;
    }

    private void HideToEdge()
    {
        if (_quick?.CanShowEntry != true && !CanRestoreMainWindow)
        {
            HomeMessage.Text = "暂时没有可用的找回入口，已保留主窗口。";
            return;
        }
        Hide();
        _quick?.Collapse(false);
        _quick?.ShowEntry();
        if (!_entryHint && _tray is not null)
        {
            _entryHint = true;
            string tip = _quick?.CanShowEntry == true ? "点击屏边快捷入口即可操作，后台继续运行。" :
                "从系统托盘可打开主窗，后台继续运行。";
            _tray.ShowBalloonTip(3000, "NPEduTools 已收起", tip, Forms.ToolTipIcon.Info);
        }
    }

    private async Task TouchPollAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!_touchBusy)
            {
                long generation = _touchUiGeneration;
                try
                {
                    var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "presentation.touch.status"));
                    if (!_touchBusy && !token.IsCancellationRequested && generation == _touchUiGeneration) ApplyTouch(response);
                }
                catch (Exception ex) when (IsManagementError(ex))
                {
                    if (!_touchBusy && !token.IsCancellationRequested && generation == _touchUiGeneration)
                    { _touchState = null; TouchStatusText.Text = "后台未连接，正在重连…"; RefreshTouchControls(); }
                }
            }
            await TryStartupTouchAsync();
            try { await Task.Delay(800, token); } catch (OperationCanceledException) { break; }
        }
    }

    private void ApplyTouch(HostResponse response)
    {
        _touchState = response.TouchAssist;
        TouchStatusText.Text = _touchState?.Error ?? _touchState?.State ?? "后台版本不支持触摸辅助，请停止后台后重新打开。";
        _updatingTouch = true;
        TouchCompatibility.IsChecked = _touchState?.AllowUnmarkedMouse ?? false;
        _updatingTouch = false;
        RefreshTouchControls();
    }

    private void RefreshTouchControls()
    {
        TouchPowerButton.IsEnabled = !_touchBusy && !_exitBusy && !_lifetime.IsCancellationRequested && _touchState is not null;
        TouchPowerButton.Content = _touchState?.Running == true ? "停止辅助" : "开启辅助";
        TouchPauseButton.Visibility = _touchState?.Running == true ? Visibility.Visible : Visibility.Collapsed;
        TouchPauseButton.IsEnabled = TouchPowerButton.IsEnabled;
        TouchPauseButton.Content = _touchState?.Paused == true ? "继续辅助" : "暂停辅助";
        TouchCompatibility.IsEnabled = TouchPowerButton.IsEnabled;
        if (_trayPause is not null)
        {
            _trayPause.Enabled = TouchPowerButton.IsEnabled && _touchState?.Running == true;
            _trayPause.Text = _touchState?.Paused == true ? "继续触摸辅助" : "暂停触摸辅助";
        }
        TouchStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            _touchState?.Error is not null ? "TeacherErrorBrush" : _touchState?.Running != true ? "TeacherMutedBrush" :
            _touchState.Paused ? "TeacherWarningBrush" : "TeacherSuccessBrush");
        RefreshQuick();
    }

    private void RefreshQuick() => _quick?.Update(_touchState, TouchStatusText.Text, TouchPowerButton.IsEnabled,
        _launchMessage ?? _model.Connection, StartButton.IsEnabled && !_actionInProgress && !_adminBusy && !_exitBusy && !_lifetime.IsCancellationRequested,
        _restartOfferedFor is null ? "启动" : "管理员重启");

    private async Task ChangeTouchAsync(string action)
    {
        if (_touchBusy || _exitBusy || _lifetime.IsCancellationRequested) return;
        _touchUiGeneration++;
        _touchBusy = true; RefreshTouchControls();
        TouchStatusText.Text = action == "disable" ? "正在停止辅助…" : "正在应用操作…";
        RefreshQuick();
        try
        {
            var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "presentation.touch." + action));
            if (!_lifetime.IsCancellationRequested) ApplyTouch(response);
        }
        catch (Exception ex) when (IsManagementError(ex))
        {
            if (!_lifetime.IsCancellationRequested)
            { _touchState = null; TouchStatusText.Text = "暂未确认结果，正在重新读取状态…"; }
        }
        finally { _touchBusy = false; RefreshTouchControls(); }
    }

    private async void TouchPowerClicked(object sender, RoutedEventArgs e)
    {
        _startupTouchPending = false;
        await ChangeTouchAsync(_touchState?.Running == true ? "disable" : "enable");
    }
    private async void TouchPauseClicked(object sender, RoutedEventArgs e)
    {
        _startupTouchPending = false;
        await ChangeTouchAsync(_touchState?.Paused == true ? "resume" : "pause");
    }
    private async void TouchCompatibilityChanged(object sender, RoutedEventArgs e)
    {
        if (!_updatingTouch && IsLoaded) await ChangeTouchAsync(TouchCompatibility.IsChecked == true ? "compat.on" : "compat.off");
    }

    private async Task<HostResponse> ManagementRequestAsync(HostRequest request)
    {
        var authorized = await NoiseManagementDialog.AuthorizeAsync(this, _pipe, request);
        if (authorized is null) return new(Protocol.Version, request.RequestId, "Rejected", "MANAGEMENT_CANCELLED", "未验证，定时监测继续。");
        request = authorized;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await HostClient.RequestAsync(_pipe, request, deadline.Token);
    }

    private async Task ManagementLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            long generation = _launchUiGeneration;
            try
            {
                if (!_actionInProgress && !_exitBusy)
                {
                    var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "classisland.execution.get", OperationId: _pendingStartId));
                    if (!token.IsCancellationRequested && CurrentLaunchQuery(generation))
                    {
                        bool reconcile = _hasReadLaunchConfiguration && (!_configurationLoaded ||
                            response.Launch?.Settings.Revision > _configurationRevision);
                        ShowLaunchData(response);
                        if (reconcile && _configurationLoaded) await CheckSavedProgramAsync(response.Launch, generation);
                    }
                }
            }
            catch (Exception ex) when (IsManagementError(ex))
            {
                if (!token.IsCancellationRequested && CurrentLaunchQuery(generation))
                {
                    StartButton.IsEnabled = false;
                    LaunchResultText.Text = "暂时无法读取启动结果，连接恢复后继续查询。";
                }
            }
            if (IsVisible && SettingsPage.Visibility == Visibility.Visible)
            {
                if (ConnectionsSettingsPanel.Visibility == Visibility.Visible) await RefreshClassIslandBridgeAsync();
            }
            await RefreshManagedStartupAsync(token);
            if (HomePage.IsVisible || GuardSettingsPanel.IsVisible) RefreshClassroomGuard();
            RefreshQuick();
            try { await Task.Delay(1000, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private bool CurrentLaunchQuery(long generation) => generation == _launchUiGeneration &&
        !_lifetime.IsCancellationRequested && !_actionInProgress && !_exitBusy;

    private void ShowLaunchData(HostResponse response) => ApplyLaunchData(response);

    private void ApplyLaunchData(HostResponse response, string? submittedPath = null, bool reload = false)
    {
        if (response.Launch is not { } data)
        {
            WarnPathConfiguration(response.Message);
            return;
        }
        ApplyClassIslandConfiguration(data, submittedPath, reload);
        var operation = data.Execution;
        if (_unifiedVerification is { } verifying && operation?.RequestId == verifying)
        {
            if (operation.Outcome == "Running") SetLaunchMessage("ClassIsland 进程已确认，正在等待课程接口…");
            else { SetLaunchMessage(operation.Message); _launchSucceeded = operation.Outcome == "Succeeded"; _unifiedVerification = null; }
        }
        else if (_unifiedVerification is not null && response.ErrorCode == "ExecutionNotFound")
        {
            _unifiedVerification = _pendingStartId = null;
            SetLaunchMessage("连接验证请求未记录，请重新核实当前实例。再次点击会先检查是否已运行。");
        }
        if (_pendingStartId is null || operation?.RequestId == _pendingStartId)
        {
            LaunchResultText.Text = operation?.Message ?? "暂无启动记录";
            LaunchTimeText.Text = operation is null ? "" :
                $"启动记录（Windows 时间）{operation.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  {OutcomeName(operation.Outcome)}";
            if (operation?.Outcome != "Running") _pendingStartId = null;
        }
        StartButton.IsEnabled = !_actionInProgress && _pendingStartId is null && operation?.Outcome != "Running" && data.StorageWarning is null && response.Outcome != "Failed";
        if (_adminBusy) StartButton.IsEnabled = false;
        RefreshAdminControls();
    }

    private static string OutcomeName(string outcome) => outcome switch
    {
        "Running" => "正在验证", "Succeeded" => "已就绪", "Failed" => "失败", "TimedOut" => "就绪超时", _ => "结果待核实"
    };

    private void BrowseClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 ClassIsland 程序", Filter = "ClassIsland 程序|ClassIsland.exe;ClassIsland.Desktop.exe|可执行文件|*.exe",
            CheckFileExists = true, Multiselect = false
        };
        if (picker.ShowDialog(this) == true) ExecutablePathBox.Text = picker.FileName;
    }

    private async void SavePathClicked(object sender, RoutedEventArgs e) => await SavePathAsync();

    private async Task SavePathAsync()
    {
        if (!CanSavePath) return;
        var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "classisland.config.set",
            ExecutablePath: ExecutablePathBox.Text.Trim(), ExpectedRevision: _configurationRevision);
        if (Protocol.Validate(request) is not null) { RefreshPathEditor("请先选择有效的程序路径。"); return; }
        long generation = ++_launchUiGeneration;
        _actionInProgress = true;
        StartButton.IsEnabled = false;
        RefreshAdminControls();
        try
        {
            var response = await ManagementRequestAsync(request);
            if (_lifetime.IsCancellationRequested) return;
            if (generation != _launchUiGeneration)
            {
                _configurationLoaded = false;
                WarnPathConfiguration("后台连接已变化，请重新读取配置后核对保存结果。");
                return;
            }
            if (response.Outcome == "Succeeded" && response.Launch is null)
                throw new InvalidDataException("Missing saved configuration.");
            if (response.ErrorCode == "ConfigurationConflict" && response.Launch is { } conflict &&
                conflict.Settings.Revision <= _configurationRevision)
            {
                // A replaced Host may start with a different revision sequence.
                _configurationLoaded = false;
                _classIslandPathDraftRevision = _configurationRevision;
            }
            if (response.Outcome == "Succeeded" || response.ErrorCode == "ConfigurationConflict" ||
                response.Launch?.StorageWarning is not null)
            {
                ApplyLaunchData(response, response.Outcome == "Succeeded" ? request.ExecutablePath : null);
                await CheckSavedProgramAsync(response.Launch, generation);
            }
            else if (response.ErrorCode == "StorageUnavailable") WarnPathConfiguration(response.Message);
            else if (PathInputMatches(request.ExecutablePath)) RefreshPathEditor(response.Message);
        }
        catch (Exception ex) when (IsManagementError(ex))
        {
            if (!_lifetime.IsCancellationRequested)
            {
                _configurationLoaded = false;
                ShowClassIslandProgramStatus(null, "保存状态待核实");
                WarnPathConfiguration("未能确认路径已保存，请重新读取配置后核对。");
            }
        }
        finally { _actionInProgress = false; RefreshAdminControls(); }
    }

    private async void ReloadClicked(object sender, RoutedEventArgs e) => await ReloadConfigurationAsync();

    private async Task ReloadConfigurationAsync()
    {
        if (_actionInProgress || _exitBusy) return;
        long generation = ++_launchUiGeneration;
        try
        {
            var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "classisland.config.get"));
            if (!CurrentLaunchQuery(generation)) return;
            if (response is not { Outcome: "Succeeded", Launch: not null })
            {
                WarnPathConfiguration(response.Message);
                return;
            }
            ApplyLaunchData(response, reload: true);
            await CheckSavedProgramAsync(response.Launch, generation);
        }
        catch (Exception ex) when (IsManagementError(ex))
        { if (CurrentLaunchQuery(generation)) WarnPathConfiguration("后台未连接，暂时无法读取配置。"); }
    }

    private static bool IsManagementError(Exception ex) => ex is IOException or InvalidDataException or JsonException or
        TimeoutException or OperationCanceledException or UnauthorizedAccessException;

    private void StopClicked(object sender, RoutedEventArgs e)
    {
        if (_exitBusy || _adminBusy || _actionInProgress) return;
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            if (!IsActive) RestoreWindow();
            ReviewBackgroundExit();
        }
        else _ = StopHostAsync(reviewed: false);
    }

    private async Task StopHostAsync(bool reviewed)
    {
        if (_exitBusy || _adminBusy || _actionInProgress) return;
        _exitBusy = true;
        ExitButton.IsEnabled = false;
        RefreshTouchControls();
        long visit = _exitPageVersion;
        // _exitBusy prevents a new Host launch while shutdown is being negotiated.
        void ExitStatus(string message)
        {
            HomeMessage.Text = message;
            if (reviewed && !HomePage.IsVisible) ShowExitFeedback(message);
            else ExitFeedback.Visibility = Visibility.Collapsed;
        }
        bool LeftBeforeVerification()
        {
            if (!reviewed || IsExitPageCurrent(visit)) return false;
            ExitStatus("已离开退出确认页，本次未继续退出。");
            return true;
        }
        bool shutdownDispatched = false, exitPrepared = false;
        const string partialExit = "退出尚未完成。本场监测或录课设置可能已变化，请核对当前状态。";
        try
        {
            if (!reviewed && !StudyActionConfirmation.Ask(this, "退出后台",
                "退出会停止本机后台及本场自习监测，后续排程保留。自动录课会关闭，当前录制将尝试保存。\n确认后会先核对本机适用的现场退出权限。")) return;
            ExitStatus("正在核对能否退出后台…");
            var shutdownRequest = new HostRequest(Protocol.Version, Guid.NewGuid(), "host.stop");
            if (Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var modeHost))
            {
                modeHost.Dispose();
                var classroom = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "classroom.status"));
                if (LeftBeforeVerification()) return;
                if (classroom is not { Outcome: "Succeeded", ClassroomMode: not null } &&
                    classroom.ErrorCode is not ("UnknownCapability" or "ClassroomUnavailable"))
                {
                    ExitStatus("课堂模式状态未确认，未发起退出验证。请刷新后再试。");
                    RestoreWindow();
                    return;
                }
                if (classroom.ClassroomMode?.Busy == true)
                {
                    ExitStatus("课堂模式正在切换，请等待完成或处理提示后再退出。");
                    ShowClassroomMode();
                    return;
                }
                var recording = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "recording.status"));
                if (LeftBeforeVerification()) return;
                if (recording is not { Outcome: "Succeeded", Recording: not null, Automatic: not null })
                {
                    ExitStatus("当前录制状态未确认，未发起退出验证。请等待后台重新连接。");
                    RestoreWindow();
                    return;
                }
                using var accessDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                accessDeadline.CancelAfter(5000);
                var protection = await ClassroomActionAccess.ReadAsync(_pipe, accessDeadline.Token);
                if (LeftBeforeVerification()) return;
                if (protection is not { Outcome: "Succeeded", NoiseProtection: { } protectionState })
                {
                    ExitStatus("退出权限暂未确认，请刷新后台连接。");
                    RestoreWindow();
                    return;
                }
                var exitMode = ClassroomActionAccess.Mode(protectionState, "maintenance");
                if (ClassroomActionAccess.Blocked(protectionState, exitMode) is { } blocked)
                {
                    ExitStatus(protectionState.ManagedBackgroundPolicyPending
                        ? "退出后台：学校策略或验证条件待确认，请联系学校管理员。"
                        : $"退出后台：{blocked}");
                    RestoreWindow();
                    return;
                }
                // Start a timed exit attempt only after confirmation and read-only checks.
                StudyExitState? exitState=null;
                try {
                    var begun=await ManagementRequestAsync(shutdownRequest with{Capability="study.exit.begin"});
                    if(begun.ErrorCode is "UnknownCapability" or "STUDY_EXIT_UNSUPPORTED")await ManagementRequestAsync(shutdownRequest with{Capability="study.photos.exit-intent"});
                    else if(begun.StudyExit is {State:"Failed"} failure){ShowStudyExitWarning(failure);ExitStatus("退出验证未通过，后台继续运行。");return;}
                    else if(begun.Outcome=="Rejected"){ExitStatus(begun.Message);return;}
                    else if (begun.StudyExit is { State: "Waiting" } waiting)
                    {
                        if (waiting.AttemptId != shutdownRequest.RequestId)
                        {
                            ExitStatus("退出验证与本次请求不符，未继续退出。");
                            return;
                        }
                        exitState = waiting;
                    }
                }catch(Exception e2)when(IsManagementError(e2)){ExitStatus("无法确认本次退出验证，后台继续运行。");return;}
                if (exitState is null && LeftBeforeVerification()) return;
                string? denial = null;
                long started = Stopwatch.GetTimestamp();
                var authorized = await NoiseManagementDialog.AuthorizeAsync(this, _pipe, shutdownRequest, exitState, ReadStudyExitAsync,
                    ShowStudyExitWarning, expectedAccess: protectionState, reportBlocked: reviewed ? reason => denial = reason : null,
                    stillCurrent: reviewed && exitState is null ? () => IsExitPageCurrent(visit) : null,
                    verifyInWorkspace: reviewed ? (target, state, mode) => VerifyWorkspaceExitAsync(target, state, mode,
                        exitState, started, reason => denial = reason) : null);
                if (authorized is null || reviewed && exitState is null && !IsExitPageCurrent(visit))
                {
                    ExitStatus(denial ?? "未验证，后台与录课设置保持原状态。");
                    return;
                }
                shutdownRequest = authorized;
                try
                {
                    using var photoWait = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await HostClient.RequestAsync(_pipe, shutdownRequest with { Capability = "study.photos.flush", NoiseAuthorization = null, TimeoutMs = 6000 }, photoWait.Token);
                }
                catch (Exception e2) when (IsManagementError(e2)) { }
                // Fence scheduled starts and journal authorized intent before touching automatic recording.
                if (!_recording.StateAvailable || !_recording.AutomaticAvailable)
                {
                    ExitStatus("当前录制状态未确认，未发送停止后台请求。请等待状态恢复。");
                    ShowRecording();
                    return;
                }
                exitPrepared = true;
                var prepared = await NoiseManagementDialog.Request(_pipe, shutdownRequest with { Capability = "noise.management.prepare-exit" });
                if (prepared.Outcome != "Succeeded") { ExitStatus(prepared.Message); RestoreWindow(); return; }
            }
            // Do not skip saving based on a cached idle snapshot while the Host
            // still exists. Closing the window alone remains independent of this command.
            if ((!_recording.StateAvailable || !_recording.AutomaticAvailable) && Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var recordingHost))
            {
                recordingHost.Dispose();
                ExitStatus(exitPrepared ? partialExit : "当前录制状态未确认，请等待后台重新连接后再退出。");
                ShowRecording(); return;
            }
            if (_recording.Automatic.Enabled) await _recording.SetAutomaticAsync("disable");
            if ((!_recording.StateAvailable || !_recording.AutomaticAvailable) && Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var receiptHost))
            {
                receiptHost.Dispose();
                ExitStatus(partialExit);
                ShowRecording(); return;
            }
            if (_recording.State.Active)
            {
                ExitStatus("正在保存微课，完成后退出…");
                if (!await _recording.StopAndSaveAsync())
                { ExitStatus(partialExit + " 微课未能确认保存，请检查录制状态和保留片段。"); ShowRecording(); return; }
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            if (!Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var existing)) { await _recording.DisposeAsync(); _exiting = true; Close(); return; }
            existing.Dispose();
            shutdownDispatched = true;
            var response = await HostClient.RequestAsync(_pipe, shutdownRequest, deadline.Token);
            if (response.Outcome != "Succeeded")
            {
                shutdownDispatched = false;
                ExitStatus(exitPrepared ? partialExit + " " + response.Message : response.Message);
                if (response.ErrorCode == "ClassroomBusy") ShowClassroomMode();
                return;
            }
            _lifetime.Cancel();
            if (_watch is not null) await _watch;
            if (_management is not null) await _management;
            if (_touchPoll is not null) await _touchPoll;
            // The response acknowledges acceptance; wait for the instance to release its ownership handle.
            while (Mutex.TryOpenExisting($@"Local\{_pipe}.Host", out var instance))
            {
                instance.Dispose();
                await Task.Delay(100, deadline.Token);
            }
            await _recording.DisposeAsync();
            _exiting = true; Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or TimeoutException or
            OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (shutdownDispatched) _lifetime.Cancel(); // An uncertain accepted stop must not silently launch a replacement Host.
            ShowClassroomModeState(null);
            _model.Disconnected("未能确认后台已停止。请先核对当前状态。");
            ExitStatus(exitPrepared || shutdownDispatched ? partialExit : "未能核对后台状态，未发送停止命令。");
            RestoreWindow();
        }
        finally
        {
            _exitBusy = false;
            ExitButton.IsEnabled = true;
            if (!_exiting && !_lifetime.IsCancellationRequested) RefreshTouchControls();
            if (reviewed && IsExitPageCurrent(visit) && IsActive && !_exiting) ExitButton.Focus();
        }
    }
}
