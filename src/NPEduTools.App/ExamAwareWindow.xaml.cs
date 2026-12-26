using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ExamAwareWindow : Window
{
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    internal ExecutableProbe ProgramProbe { get; set; } = ExecutableProbe.For(File.Exists);
    private sealed record ProgramCheck(string Path)
    {
        internal long CompletedAt;
        internal bool? Available;
    }
    private ProgramCheck? _programCheck;
    private long _revision;
    private long _generation;
    private ExamAwareStatus? _state;
    private Action? _returnToWorkspace;
    private bool _workspaceAwaitingStatus;
    private bool _busy, _closing, _wasConnected, _protocolMismatch;
    public ExamAwareWindow(string pipe)
    {
        _pipe = pipe;
        InitializeComponent();
        DesktopDialogSizing.Attach(this, pipe);
        PageScroll.SizeChanged += (_, e) => UpdatePageLayout(e.NewSize.Width);
        PageScroll.IsVisibleChanged += (_, _) =>
        {
            if (PageScroll.IsVisible) return;
            _programCheck = null;
            DismissReview();
        };
        PageScroll.PreviewKeyDown += ReviewKeyDown;
        Closing += (_, e) => { if (!_closing) { e.Cancel = true; CancelPlanRead(); Hide(); } };
        Closed += (_, _) => { _closing = true; _lifetime.Cancel(); };
        Render(null);
        _ = PollAsync();
    }
    public void Shutdown()
    {
        if (_closing) return;
        _closing = true;
        _lifetime.Cancel();
        Close();
    }

    internal void SetWorkspaceReturn(Action returnTo)
    {
        _returnToWorkspace = returnTo;
        ExamAwareBackButton.Visibility = Visibility.Visible;
    }

    internal void FocusWorkspaceEntry() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (!_closing && WorkspacePanel.Visible(this) && WorkspacePanel.DialogOwner(this).IsActive)
        {
            PageScroll.ScrollToTop();
            ExamAwareBackButton.Focus();
        }
    });

    internal void WorkspaceVisibilityChanged(bool visible)
    {
        if (_closing) return;
        _generation++;
        _workspaceAwaitingStatus = true;
        _programCheck = null;
        _planPreparation?.ObservePoll(null);
        if (visible) Render(_state);
        else CancelPlanRead();
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (_review is not null) DismissReview(restoreFocus: true);
        else _returnToWorkspace?.Invoke();
    }
    private void UpdatePageLayout(double contentWidth)
    {
        bool compact = contentWidth > 0 && contentWidth < 600;
        PageStack.Margin = WorkspacePanel.Embedded(this) ? new Thickness(4, 0, 4, 12) : compact ? new Thickness(12, 10, 12, 14) : new Thickness(18, 14, 18, 18);
        PageTitle.FontSize = compact ? 22 : 26;
        OverviewCard.Padding = compact ? new Thickness(12, 10, 12, 10) : new Thickness(16, 12, 16, 12);
        UpdateConnectionColumns(contentWidth);
    }
    private async Task<HostResponse> RequestAsync(string capability, bool save = false, bool? autoStartEnabled = null, long? expectedRevision = null,
        ExamAwarePlanInput? plan = null, Guid? requestId = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, requestId ?? Guid.NewGuid(), capability,
            ExecutablePath: save ? Executable.Text.Trim() : null,
            ExpectedRevision: expectedRevision ?? (save ? _revision : null), AutoStartEnabled: autoStartEnabled, ExamPlan: plan), deadline.Token);
    }
    private void CheckProgram(ExamAwareStatus? state)
    {
        if (_closing || _workspaceAwaitingStatus || !WorkspacePanel.Visible(this) ||
            state?.ExecutablePath is not { } path || !Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            _programCheck = null;
            return;
        }

        var previous = _programCheck;
        bool same = previous is not null && SamePath(previous.Path, path);
        if (same && (previous!.CompletedAt == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(previous.CompletedAt).TotalSeconds < 5)) return;
        // Keep a known result during a periodic refresh, never across a path change or page visit.
        _programCheck = new(path) { Available = same ? previous!.Available : null };
        _ = UpdateProgramAsync(_programCheck);
    }

    private async Task UpdateProgramAsync(ProgramCheck check)
    {
        // Even a cached or immediately completed probe must not recursively re-enter Render.
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (!ReferenceEquals(_programCheck, check) || _closing) return;
        bool? available;
        try { available = await ProgramProbe.CheckAsync(check.Path, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        if (_closing || !WorkspacePanel.Visible(this) || !ReferenceEquals(_programCheck, check)) return;
        check.Available = available;
        check.CompletedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Render(_state);
    }
    private void SetBadge(string label, string brushKey)
    {
        BridgeStateLabel.Text = label;
        BridgeStateLabel.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        BridgeBadge.SetResourceReference(Border.BorderBrushProperty, brushKey);
    }
    private void RenderOverview(ExamAwareStatus? state, bool missingLocal)
    {
        if (state is null)
        {
            ProgramSummaryText.Text = "程序：状态待确认";
            ProgramSummaryText.ToolTip = null;
            VersionText.Text = "版本：未知（未连接后台）";
            if (_protocolMismatch)
            {
                SetBadge("协议不匹配", "TeacherErrorBrush");
                NextActionText.Text = "请等后台恢复兼容协议后再操作。";
            }
            else
            {
                SetBadge("暂无法核对", "TeacherMutedBrush");
                NextActionText.Text = "正在等待 NPEduTools 后台。原配对和路径草稿仍保留。";
            }
            return;
        }

        bool hasPath = !string.IsNullOrWhiteSpace(state.ExecutablePath);
        string fileName = hasPath ? Path.GetFileName(state.ExecutablePath!) : "";
        ProgramSummaryText.Text = !hasPath
            ? "程序：未登记 ExamAware.exe"
            : missingLocal
                ? $"程序：{fileName}（未检测到文件）"
                : $"程序：{fileName}（已登记）";
        ProgramSummaryText.ToolTip = hasPath ? state.ExecutablePath : null;
        VersionText.Text = state.AppVersion is null
            ? "版本：未知（未连接桥接）"
            : state.BridgeState == "Connected"
                ? $"版本：{state.AppVersion}" + (state.Packaged == false ? "（开发环境 · 桥接已认证）" : "（正式版 · 桥接已认证）")
                : state.BridgeState == "UnsupportedVersion"
                    ? $"版本：{state.AppVersion}（未受支持）"
                    : $"版本：{state.AppVersion}" + (state.Packaged == false ? "（开发环境）" : "");

        if (state.BridgeState == "Unavailable")
        {
            SetBadge("连接服务不可用", "TeacherErrorBrush");
            NextActionText.Text = "本机桥接服务不可用，请检查配置目录或本地端口占用后重试；原配置已保留。";
            return;
        }
        if (!hasPath)
        {
            SetBadge("待登记程序", "TeacherWarningBrush");
            NextActionText.Text = "请选择并保存 ExamAware.exe（Windows 1.x 正式版，最低 1.5.2）。";
            return;
        }
        if (_programCheck is { Available: null } pending)
        {
            SetBadge(pending.CompletedAt == 0 ? "正在检查程序位置" : "程序位置待核实", "TeacherMutedBrush");
            NextActionText.Text = pending.CompletedAt == 0 ? "" : "暂时无法确认程序位置，稍后会自动重试。";
            return;
        }
        if (missingLocal)
        {
            SetBadge("程序文件缺失", "TeacherErrorBrush");
            NextActionText.Text = "请重新选择 ExamAware.exe 并保存位置。";
            return;
        }
        if (state.BridgeState == "UnsupportedVersion")
        {
            SetBadge("版本或平台不受支持", "TeacherErrorBrush");
            NextActionText.Text = "请确认当前运行的是 Windows 1.5.2 起的 1.x 正式版，再检查桥接插件。";
            return;
        }
        if (state.BridgeState != "Connected")
        {
            if (state.Quit?.State == "Exited")
            {
                SetBadge("桥接未连接", "TeacherMutedBrush");
                NextActionText.Text = "上次已正常退出。打开 ExamAware2 后会自动核对连接。";
            }
            else
            {
                SetBadge(_wasConnected ? "连接已断开" : "等待桥接连接", "TeacherWarningBrush");
                NextActionText.Text = _wasConnected
                    ? "先打开 ExamAware2 核对连接。需要时可检查原配对。"
                    : _firstSetup ? (_pairingExported ? "" : "按下方步骤完成桥接配对。")
                    : "先打开 ExamAware2 核对连接。首次配对可从「管理连接」开始。";
            }
            return;
        }

        bool busyOperation = state.Quit?.State is "Sending" or "AwaitingExit" ||
            state.AutoStartChange?.State == "Sending" ||
            state.PlanOperation?.State == "Sending";
        if (busyOperation)
        {
            SetBadge("操作确认中", "TeacherAccentBrush");
            NextActionText.Text = "正在等待 ExamAware2 确认当前操作，请勿重复触发；结果会随桥接状态更新。";
            return;
        }
        if (!state.CanSetAutoStart || !state.CanPresent || state.Player is not { Known: true })
        {
            SetBadge("已连接 · 部分功能不可用", "TeacherWarningBrush");
            NextActionText.Text = !state.CanSetAutoStart && !state.CanPresent
                ? "桥接已连接，但缺少自启动与放映能力（需桥接插件 0.4.0 及以上并授权）。请在“连接配置”中打开插件设置升级或授权。"
                : !state.CanPresent
                    ? "桥接已连接，但暂不支持方案放映（需桥接插件 0.4.0 及以上并授权放映与状态读取）。请打开插件设置核对。"
                    : !state.CanSetAutoStart
                        ? "桥接已连接，但暂不支持修改自启动（需桥接插件 0.3.0+ 及 app.configure 权限）。请打开插件设置核对。"
                        : "桥接已连接，但无法读取实时放映状态；请打开插件设置核对 player.observe 权限。";
            return;
        }
        if (state.Packaged == false)
        {
            SetBadge("已连接（开发版）", "TeacherWarningBrush");
            NextActionText.Text = "桥接已连接（开发环境）。放映与自启动按当前授权判断；课堂模式切换需使用正式打包版本。";
            return;
        }
        SetBadge("已连接", "TeacherSuccessBrush");
        NextActionText.Text = "";
    }
    private void Render(ExamAwareStatus? state)
    {
        if (state is not null) _protocolMismatch = false;
        _state = state;
        VersionText.Visibility = StepVisibility(!_workspaceAwaitingStatus && state?.AppVersion is not null);
        CheckProgram(state);
        bool missingLocal = _programCheck?.Available == false;
        bool pending = _programCheck is { Available: null };
        bool needsExecutable = state is not null && (string.IsNullOrWhiteSpace(state.ExecutablePath) || missingLocal);
        ProgramSummaryText.Visibility = StepVisibility(!string.IsNullOrWhiteSpace(state?.ExecutablePath));
        if (needsExecutable && !_workspaceAwaitingStatus && state is { BridgeState: not "Unavailable" }) _firstSetup = true;
        bool canChange = !_busy && !_workspaceAwaitingStatus && state is { BridgeState: not "Unavailable" };
        RuntimeActions.IsEnabled = Actions.IsEnabled = AutoStartActions.IsEnabled = MaintenanceActions.IsEnabled = canChange;
        BrowseProgramButton.IsEnabled = canChange;
        PairingActions.IsEnabled = PluginStepBody.IsEnabled = canChange && !needsExecutable && !pending;
        StartButton.IsEnabled = SettingsButton.IsEnabled = state is not null && !needsExecutable && !pending;
        RenderOverview(state, missingLocal);
        if (_workspaceAwaitingStatus && state is not null)
        {
            SetBadge("正在核对连接", "TeacherMutedBrush");
            NextActionText.Text = "正在读取当前桥接状态，已输入的内容会保留。";
        }
        bool connected = state?.BridgeState == "Connected";
        if (connected && !needsExecutable && !_workspaceAwaitingStatus)
        {
            _firstSetup = false;
            if (_pairingExported && Message.Text == PairingExportedMessage) Message.Text = "";
            _pairingExported = false;
        }
        SyncRegisteredPath(state);
        RenderConnectionSteps(state, needsExecutable);
        if (connected && !_workspaceAwaitingStatus) _wasConnected = true;
        bool ready = !_busy && !_workspaceAwaitingStatus && !needsExecutable && !pending && state?.BridgeState == "Connected" &&
            state.Quit?.State is not ("Sending" or "AwaitingExit") && state.AutoStartChange?.State != "Sending" && state.PlanOperation?.State != "Sending";
        RenderPlan(state, ready);
        QuitButton.IsEnabled = ready && _planRead is null;
        ResetPairingButton.IsEnabled = canChange && _planRead is null;
        EnableAutoStartButton.IsEnabled = ready && _planRead is null && state!.CanSetAutoStart && state.AutoStartRegistered != true;
        DisableAutoStartButton.IsEnabled = ready && _planRead is null && state!.CanSetAutoStart && state.AutoStartRegistered != false;
        AutoStartMessage.Text = state?.AutoStartChange is { } change ?
            (change.State == "Sending" ? change.Message : "上次设置结果：" + change.Message) :
            (state?.BridgeState == "Connected" && !state.CanSetAutoStart ? "修改自启动需要桥接 0.3.0 或兼容版本，并授权设置权限。" : "连接桥接并保存程序位置后，可设置当前程序的登录自启动。");
        QuitStatus.Text = state?.Quit is { } quit
            ? state.BridgeState == "Connected" && quit.State is not ("Sending" or "AwaitingExit")
                ? "上次退出：" + quit.Message
                : quit.Message
            : ready ? "退出前请保存并关闭编辑器、结束放映。" : "连接桥接并保存程序位置后可用。";
        UpdateSectionSummaries(state);
        if (_review is { } review && !ReviewCurrent(review)) InvalidateReview();
        if (state is null)
        {
            Connection.Text = _protocolMismatch ? "后台协议不匹配或回执无效，连接未确认。" : "后台连接未确认，等待重新连接。";
            AutoStartText.Text = "登录自启动登记：未知";
            AutoStartMessage.Text = "当前设置结果未知，恢复连接后重新读取。";
            QuitStatus.Text = "退出结果待确认。";
            return;
        }
        _revision = state.Revision;
        Connection.Text = state.Message;
        AutoStartText.Text = "登录自启动登记：" + (state.AutoStartRegistered switch { true => "已登记", false => "未登记", _ => "未知" });
    }
    private async Task PollAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            if (WorkspacePanel.Visible(this) && WorkspacePanel.DialogOwner(this).WindowState != WindowState.Minimized && !_busy)
            {
                long generation = _generation;
                try
                {
                    var response = await RequestAsync("examaware.status");
                    if (!_closing && !_busy && generation == _generation)
                    {
                        _workspaceAwaitingStatus = false;
                        _protocolMismatch = false;
                        // Count only completed status reads, never local renders or a submission response.
                        var status = response.Outcome == "Succeeded" || response.ExamAware?.BridgeState == "Unavailable"
                            ? response.ExamAware : null;
                        _planPreparation?.ObservePoll(status);
                        Render(status);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
                {
                    if (!_closing && !_busy && generation == _generation)
                    {
                        _workspaceAwaitingStatus = false;
                        _planPreparation?.ObservePoll(null);
                        _protocolMismatch = ex is InvalidDataException or JsonException;
                        Render(null);
                    }
                }
            }
            try { await Task.Delay(1500, _lifetime.Token); } catch (OperationCanceledException) { break; }
        }
    }
    private async Task RunAsync(string capability, bool save = false, bool? autoStartEnabled = null, long? expectedRevision = null, ExamAwarePlanInput? plan = null)
    {
        if (_closing || _busy || _workspaceAwaitingStatus || _state is null) return;
        _generation++;
        _busy = true; Render(_state);
        Message.Text = "正在等待后台确认…";
        try
        {
            var response = await RequestAsync(capability, save, autoStartEnabled, expectedRevision, plan);
            if (_closing) return;
            if (plan?.Action == "start" && response.Outcome == "Accepted")
            {
                _planPreparation = null;
                _presentationRequestId = response.RequestId;
            }
            _protocolMismatch = false;
            if (response.Outcome == "Succeeded" && (capability is "examaware.config.set" or "examaware.pairing.reset"))
                ConnectionChanged(capability);
            bool saved = save && response.Outcome == "Succeeded";
            if (saved && response.ExamAware?.ExecutablePath is { Length: > 0 } confirmed)
                ConfirmSavedPath(confirmed);
            Render(response.ExamAware);
            Message.Text = saved && HasPathDraft ? "已保存上次提交的位置，当前修改尚未保存。" : response.Message;
            if (save) _pathReceipt = Message.Text;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (_closing) return;
            _protocolMismatch = ex is InvalidDataException or JsonException;
            Render(null);
            Message.Text = _protocolMismatch
                ? "未收到有效后台回执（协议不匹配或回执无效），请先检查软件窗口及连接状态，再决定是否重试。"
                : "未收到后台结果，请先检查软件窗口及连接状态，再决定是否重试。";
        }
        finally { _busy = false; if (!_closing) Render(_state); }
    }
    private void BrowseClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 ExamAware2", Filter = "ExamAware 程序|ExamAware.exe", CheckFileExists = true };
        if (dialog.ShowDialog(WorkspacePanel.DialogOwner(this)) == true) Executable.Text = dialog.FileName;
    }
    private async void StartClicked(object sender, RoutedEventArgs e) => await RunAsync("examaware.start");
    private async void SettingsClicked(object sender, RoutedEventArgs e) => await RunAsync("examaware.settings");
    private async void PluginsClicked(object sender, RoutedEventArgs e) => await RunAsync("examaware.plugins");
    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (_closing || _busy || _workspaceAwaitingStatus || _state is null) return;
        var dialog = new SaveFileDialog { Title = "导出本机配对文件", FileName = "NPEduTools-ExamAware-pairing.json", Filter = "配对文件|*.json" };
        if (dialog.ShowDialog(WorkspacePanel.DialogOwner(this)) != true) return;
        await ExportPairingAsync(dialog.FileName);
    }
    private async Task ExportPairingAsync(string fileName)
    {
        if (_closing || _busy || _workspaceAwaitingStatus || _state is null) return;
        _generation++;
        _busy = true; Render(_state);
        Message.Text = "正在等待后台并导出配对文件…";
        bool received = false;
        try
        {
            var response = await RequestAsync("examaware.pairing.get");
            if (_closing) return;
            received = true;
            _protocolMismatch = false;
            Render(response.ExamAware);
            if (response.ExamAwarePairing is not { } pairing) { Message.Text = response.Message; return; }
            await File.WriteAllTextAsync(fileName, JsonSerializer.Serialize(pairing, Protocol.Json), _lifetime.Token);
            if (_closing) return;
            _pairingExported = _state?.BridgeState != "Connected";
            if (_pairingExported) _selectedConnectionStep = ConnectionStep.Verify;
            Message.Text = PairingExportedMessage;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (_closing) return;
            if (!received)
            {
                _protocolMismatch = ex is InvalidDataException or JsonException;
                Render(null);
            }
            Message.Text = !received && _protocolMismatch
                ? "未能导出：后台协议不匹配或回执无效，未写入配对文件。"
                : "未能导出，请检查后台连接与保存位置。";
        }
        finally { _busy = false; if (!_closing) Render(_state); }
    }
}
