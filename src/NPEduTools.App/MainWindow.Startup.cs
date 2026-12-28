using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private StartupPreferencesStore _startupStore = null!;
    private StartupPreferences _startupPreferences = new();
    private bool _updatingStartup, _startupPreferencesReadable = true, _startupTouchPending;
    private readonly Stopwatch _startupClock = Stopwatch.StartNew();
    private (bool Managed, bool PolicyPending)? _managedStartup;
    private bool? _managedStartupReachable;
    private LoginTaskStatus? _managedLoginTask;
    private Task<LoginTaskStatus>? _loginTaskQuery;
    private DateTimeOffset _nextManagedStartupCheck;
    private bool _personalStartupReconciled;

    private void InitializeStartupPreferences()
    {
        _startupStore = new(StartupPreferencesStore.PathFor(_pipe));
        try { _startupPreferences = _startupStore.Read(); }
        catch (Exception error) when (IsStartupError(error))
        {
            _startupPreferencesReadable = false;
            StartupPreferencesMessage.Text = "启动偏好未能读取，本次使用默认设置且不自动开启辅助。原文件已保留。";
            HomeMessage.Text = StartupPreferencesMessage.Text;
        }
        _startupTouchPending = _startupPreferences.EnableTouchOnLaunch;
        ShowStartupPreferences();
        RefreshLoginStartup();
    }

    public void Start(bool atLogin, bool guardRecovery = false, bool debugExternalHost = false, bool canRestoreWithLaunch = false)
    {
        _canRestoreWithLaunch = canRestoreWithLaunch;
        if (guardRecovery) _startupTouchPending = false;
        if (!debugExternalHost)
        {
            StartGuard();
            try { EnsureHostStarted(); }
            catch (Exception e) when (NPEduTools.Core.GuardTasks.StartupError(e))
            { _hostStartupFailed = true; }
        }
        // Initialize the edge and services without ever showing the main window on a quiet login.
        _quick = new QuickAccessWindow(_pipe, () => TouchPowerClicked(this, new RoutedEventArgs()),
            () => TouchPauseClicked(this, new RoutedEventArgs()), () => StartClicked(this, new RoutedEventArgs()), ShowSettings,
            OpenShortcutFromRail, ShowShortcutManager, RepairShortcut, CanRestoreMainWindow)
        {
            AddShortcut = () => EditShortcut(null)
        };
        _quick.SetShortcuts(_shortcuts);
        _quick.SetExamAwareAction(OpenExamAwareQuick);
        _quick.SetSecRandomAction(ShowSecRandom);
        _quick.SetSecRandomQuickDrawAction(QuickDrawSecRandomAsync, VerifySidebarDrawAsync);
        _quick.SetClassroomModeAction(ShowClassroomMode);
        _quick.ReturnStudy = ReturnQuickStudyAsync;
        _quick.SetStudyAction(() => ShowStudyWorkspace(_homeStudyTarget));
        RefreshWorkspaceHome();
        _ = ClassroomModePollAsync();
        ConfigureQuickRecording();
        _quick.UpdateAutomaticRecording(_recording.Automatic, _recording.AutomaticAvailable);
        RefreshRecording(_recording.State);
        RefreshShortcutControls();
        _quick.EntryVisibilityChanged += RefreshSidebarVisibility;
        _quick.ShowEntry();
        RefreshSidebarVisibility();
        _quick.SideChanged += SyncDockSide;
        SyncDockSide(_quick.LeftSide);
        RefreshQuick();
        if (!guardRecovery && (!atLogin || !_startupPreferences.EdgeOnlyAtLogin)) Show();
        _watch = WatchAsync(_lifetime.Token);
        _ = WatchSchoolMaintenanceAsync();
        _management = ManagementLoopAsync(_lifetime.Token);
        _ = NpepPollAsync();
        _ = NotificationPollAsync();
        _ = NoiseDisplayPollAsync();
        _touchPoll = TouchPollAsync(_lifetime.Token);
        if (!guardRecovery) StartOnboarding(atLogin);
    }

    private void ShowStartupPreferences()
    {
        _updatingStartup = true;
        EdgeOnlyAtLogin.IsChecked = _managedStartup is { Managed: true } || _startupPreferences.EdgeOnlyAtLogin;
        AutoTouchAtLaunch.IsChecked = _startupPreferences.EnableTouchOnLaunch;
        EdgeOnlyAtLogin.IsEnabled = _startupPreferencesReadable && _managedStartup is { Managed: false };
        AutoTouchAtLaunch.IsEnabled = _startupPreferencesReadable;
        _updatingStartup = false;
    }

    private void StartupPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingStartup || _startupStore is null || !_startupPreferencesReadable) return;
        var next = _startupPreferences with
        {
            EdgeOnlyAtLogin = _managedStartup is { Managed: false } ? EdgeOnlyAtLogin.IsChecked == true : _startupPreferences.EdgeOnlyAtLogin,
            EnableTouchOnLaunch = AutoTouchAtLaunch.IsChecked == true
        };
        try
        {
            _startupStore.Save(next);
            _startupPreferences = next;
            if (!next.EnableTouchOnLaunch) _startupTouchPending = false;
            StartupPreferencesMessage.Text = "已保存，下次启动时生效。";
        }
        catch (Exception error) when (IsStartupError(error))
        { StartupPreferencesMessage.Text = "未能保存启动偏好，请检查配置目录的访问权限。"; }
        ShowStartupPreferences();
    }

    private bool CanRegisterLogin => _pipe == PipeEndpoint.DefaultName && _upstream is null;

    private void RefreshLoginStartup()
    {
        _updatingStartup = true;
        try
        {
            RefreshManagedLoginTaskDetails();
            LoginStartupToggle.Visibility = _managedStartup is { Managed: true } ? Visibility.Collapsed : Visibility.Visible;
            WindowsStartupLink.Visibility = _managedStartupReachable == true && _managedStartup is { Managed: false }
                ? Visibility.Visible : Visibility.Collapsed;
            if (_managedStartupReachable != true)
            {
                LoginStartupToggle.IsEnabled = false;
                LoginStartupToggle.IsChecked = null;
                LoginStartupToggle.ToolTip = null;
                LoginStartupMessage.Text = _managedStartupReachable is null ? "正在核对后台的启动管理状态。"
                    : "后台暂未连接，当前学校要求待核对。";
                return;
            }
            if (_managedStartup is not { Managed: false })
            {
                LoginStartupToggle.IsEnabled = false;
                LoginStartupToggle.IsChecked = _managedLoginTask?.Registration == LoginTaskRegistration.Registered ? true : null;
                LoginStartupToggle.ToolTip = "集控设备的登录启动由学校管理。";
                LoginStartupMessage.Text = _managedStartup switch
                {
                    { PolicyPending: true } => "学校要求登录教室账号时自动启动。退出方式待确认。",
                    { Managed: true } => "学校要求登录教室账号时自动启动。能否退出后台由学校设置决定。",
                    _ => "正在核对后台的启动管理状态。"
                };
                return;
            }
            LoginStartupToggle.ToolTip = null;
            LoginStartupToggle.IsEnabled = CanRegisterLogin;
            if (!CanRegisterLogin)
            {
                LoginStartupToggle.IsChecked = false;
                LoginStartupMessage.Text = "独立测试实例不登记 Windows 登录启动项。";
                return;
            }
            using var key = Registry.CurrentUser.OpenSubKey(LoginStartup.RunKey);
            string state = key is null ? "Missing" : new LoginStartup(key, Environment.ProcessPath!).ReadState();
            LoginStartupToggle.IsChecked = state == "Registered";
            LoginStartupToggle.IsEnabled = state != "Conflict";
            LoginStartupMessage.Text = state switch
            {
                "Registered" => "已添加到当前账号的启动应用。登录时请允许 Windows 管理员授权，取消后本次不会启动。若仍未启动，请在 Windows「启动应用」中检查是否已启用。",
                "Conflict" => "同名启动项指向其他位置。请先在原位置关闭自启动，再使用此处设置。",
                _ => "尚未设置登录启动。开启后，从当前程序位置启动。"
            };
        }
        catch (Exception error) when (IsStartupError(error))
        { LoginStartupToggle.IsEnabled = false; LoginStartupToggle.IsChecked = false; LoginStartupMessage.Text = "无法读取登录启动项，请检查当前用户权限。"; }
        finally { _updatingStartup = false; }
    }

    private void LoginStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingStartup || !CanRegisterLogin || _managedStartupReachable != true || _managedStartup is not { Managed: false }) return;
        string? failure = null;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(LoginStartup.RunKey, true);
            new LoginStartup(key, Environment.ProcessPath!).SetEnabled(LoginStartupToggle.IsChecked == true);
        }
        catch (Exception error) when (IsStartupError(error))
        { failure = error is InvalidDataException or InvalidOperationException ? error.Message : "未能更新登录启动项，请检查当前用户权限。"; }
        RefreshLoginStartup();
        if (failure is not null) LoginStartupMessage.Text = failure;
    }

    private async Task RefreshManagedStartupAsync(CancellationToken token)
    {
        if (DateTimeOffset.UtcNow < _nextManagedStartupCheck) return;
        _nextManagedStartupCheck = DateTimeOffset.UtcNow.AddSeconds(5);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var reply = await ClassroomActionAccess.ReadAsync(_pipe, deadline.Token);
            if (token.IsCancellationRequested) return;
            if (reply is not { Outcome: "Succeeded", NoiseProtection: { } protection })
            {
                MarkManagedStartupUnavailable();
                return;
            }
            var state = (protection.ManagedBackground, protection.ManagedBackgroundPolicyPending);
            bool changed = _managedStartupReachable != true || _managedStartup != state;
            _managedStartupReachable = true;
            if (_managedStartup != state)
            {
                _managedStartup = state;
                _managedLoginTask = null;
                _personalStartupReconciled = false;
                ShowStartupPreferences();
            }
            if (changed) RefreshLoginStartup();
            bool reconcile = !_personalStartupReconciled && CanRegisterLogin && _startupPreferencesReadable;
            if (state.ManagedBackground && (reconcile || HomePage.IsVisible || GuardSettingsPanel.IsVisible || GeneralSettingsPanel.IsVisible))
                await RefreshManagedLoginTaskAsync(token);
            if (!token.IsCancellationRequested && reconcile && (!state.ManagedBackground ||
                _managedLoginTask is { Registration: LoginTaskRegistration.Registered, Maintenance: false }))
                _personalStartupReconciled = ReconcilePersonalLogin(state.ManagedBackground);
        }
        catch (Exception error) when (IsManagementError(error))
        {
            if (!token.IsCancellationRequested) MarkManagedStartupUnavailable();
        }
    }

    private void MarkManagedStartupUnavailable()
    {
        if (_managedStartupReachable == false) return;
        _managedStartupReachable = false;
        _managedLoginTask = null;
        RefreshLoginStartup();
    }

    private async Task RefreshManagedLoginTaskAsync(CancellationToken token)
    {
        var query = _loginTaskQuery ??= Task.Run(() => new GuardTasks(AppContext.BaseDirectory, _pipe, _upstream).ReadLoginTask());
        LoginTaskStatus status;
        try { status = await query.WaitAsync(TimeSpan.FromSeconds(2), token); }
        catch (TimeoutException) { status = new(LoginTaskRegistration.Unavailable, false); }
        finally { if (query.IsCompleted) _loginTaskQuery = null; }
        if (token.IsCancellationRequested || _managedLoginTask == status) return;
        _managedLoginTask = status;
        RefreshLoginStartup();
    }

    private void RefreshManagedLoginTaskDetails()
    {
        bool visible = _managedStartupReachable == true && _managedStartup is { Managed: true };
        ManagedLoginTaskDetails.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        string component = _managedLoginTask?.ProblemRole switch
        {
            "Login" => "登录任务",
            "Guard" => "守护任务",
            "App" => "应用任务",
            "Host" => "后台任务",
            "Registration" => "守护登记",
            "Stop" => "停机记录",
            _ => ""
        };
        ManagedLoginTaskRegistration.Text = "Windows 任务 · " + component + (_managedLoginTask?.Registration switch
        {
            LoginTaskRegistration.Registered => "已登记，登录和恢复任务匹配当前安装和账号",
            LoginTaskRegistration.Missing => "缺失，请联系维护人员",
            LoginTaskRegistration.Disabled => "已禁用，请联系维护人员",
            LoginTaskRegistration.Conflicting => "与当前安装或账号不匹配，请联系维护人员",
            LoginTaskRegistration.Unavailable => "暂无法读取",
            _ => "正在核对"
        });
        ManagedLoginTaskRun.Text = "登录任务上次运行 · " + DescribeLoginTaskRun(_managedLoginTask);
        ManagedLoginTaskMaintenance.Visibility = _managedLoginTask?.Maintenance == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string DescribeLoginTaskRun(LoginTaskStatus? status)
    {
        if (status is { LastResult: 0x41303 }) return "从未运行";
        if (status is not { LastRun: { Year: >= 2000 } time, LastResult: int result }) return "暂无可核对的记录";
        string outcome = result switch
        {
            0 => "登录任务已执行，请核对守护和后台",
            0x41301 => "任务正在运行",
            0x41306 => "任务已停止",
            0x41325 => "任务正在排队",
            >= 0x41300 and <= 0x413FF => "暂无完成结果",
            _ => $"任务运行失败（0x{result:X8}）"
        };
        return $"{time:g} · {outcome}";
    }

    // Avoid an extra elevation prompt from an older personal startup entry
    // once the school's verified Task Scheduler entry owns the same logon.
    private bool ReconcilePersonalLogin(bool managed)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LoginStartup.RunKey, writable: true);
            string state = key is null ? "Missing" : new LoginStartup(key, Environment.ProcessPath!).ReadState();
            if (managed && state == "Registered")
            {
                SavePersonalLoginSuspended(true);
                new LoginStartup(key!, Environment.ProcessPath!).SetEnabled(false);
            }
            else if (!managed && _startupPreferences.PersonalLoginSuspended && state != "Conflict")
            {
                using var write = Registry.CurrentUser.CreateSubKey(LoginStartup.RunKey, true);
                new LoginStartup(write, Environment.ProcessPath!).SetEnabled(true);
                SavePersonalLoginSuspended(false);
                RefreshLoginStartup();
            }
            return !(!managed && state == "Conflict" && _startupPreferences.PersonalLoginSuspended);
        }
        catch (Exception error) when (IsStartupError(error)) { return false; }
    }

    private void SavePersonalLoginSuspended(bool suspended)
    {
        if (_startupPreferences.PersonalLoginSuspended == suspended) return;
        var saved = _startupPreferences with { PersonalLoginSuspended = suspended };
        _startupStore.Save(saved);
        _startupPreferences = saved;
    }

    private void OpenWindowsStartupClicked(object sender, RoutedEventArgs e)
    {
        try { using var process = Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { LoginStartupMessage.Text = "无法打开 Windows 设置，可在任务管理器的“启动应用”中查看。"; }
    }

    private async Task TryStartupTouchAsync()
    {
        if (!_startupTouchPending || _touchBusy || _exitBusy || _lifetime.IsCancellationRequested) return;
        if (_startupClock.Elapsed > TimeSpan.FromSeconds(30))
        {
            _startupTouchPending = false;
            HomeMessage.Text = "启动时未能连接触摸辅助，请在快捷面板中手动开启。";
            return;
        }
        if (_touchState is null) return;
        _startupTouchPending = false; // Consume before awaiting: never replay after failure or Host restart.
        if (_touchState.Running) return; // Preserve an existing pause as well.
        if (_touchState.Error is null) await ChangeTouchAsync("enable");
        if (_touchState?.Running != true || _touchState.Error is not null)
            HomeMessage.Text = "触摸辅助未能自动开启，请查看辅助状态并手动重试。";
    }

    private static bool IsStartupError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        JsonException or SecurityException or InvalidOperationException or ArgumentException;
}
