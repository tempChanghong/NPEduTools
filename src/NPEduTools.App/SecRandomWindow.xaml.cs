using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class SecRandomWindow : Window
{
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private SecRandomState? _state;
    private SecRandomState? _lastKnownState;
    private SecRandomOperation? _lastDrawOperation;
    private SecRandomOperation? _pendingReconciliation;
    private (Guid Id, string Message)? _recoveryError;
    private Guid? _openRequest, _floatRequest;
    private Guid? _drawFromPreviousPath;
    private Guid? _winnerBeforeRejection;
    private Action? _returnToWorkspace;
    private long _generation;
    private bool _busy, _closing, _configurationPresented, _floatToggledByUser, _applyingFloatLayout;
    private bool _syncingPath, _pathEdited;
    private long _pathEditSequence;
    private long? _pathBaseRevision;
    private string _basePath = "";
    public SecRandomWindow(string pipe)
    {
        _pipe = pipe; InitializeComponent();
        DesktopDialogSizing.Attach(this, pipe);
        PageScroll.SizeChanged += (_, e) => UpdateResponsiveLayout(e.NewSize.Width);
        PageScroll.IsVisibleChanged += (_, _) => { if (!PageScroll.IsVisible) DismissReceiptConfirmation(); };
        PageScroll.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _confirmingReceipt is null) return;
            e.Handled = true;
            DismissReceiptConfirmation();
            AcknowledgeButton.Focus();
        };
        Closing += (_, e) => { if (!_closing) { e.Cancel = true; Hide(); } };
        Closed += (_, _) => _lifetime.Cancel();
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

    internal void SetWorkspaceNavigation(Action returnTo)
    {
        _returnToWorkspace = returnTo;
        BackButton.Visibility = Visibility.Visible;
    }

    internal void FocusWorkspaceEntry() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (_closing || !WorkspacePanel.Visible(this) || !WorkspacePanel.DialogOwner(this).IsActive) return;
        PageScroll.ScrollToTop();
        BackButton.Focus();
    });

    internal void WorkspaceVisibilityChanged(bool visible)
    {
        if (_closing) return;
        _generation++;
        if (visible && !_busy)
        {
            _state = null;
            RefreshView();
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e) => _returnToWorkspace?.Invoke();

    private bool IsStacked(double width) => width < (WorkspacePanel.Embedded(this) ? 840 : 650);

    private void UpdateResponsiveLayout(double width)
    {
        bool stacked = IsStacked(width);
        PageStack.Margin = WorkspacePanel.Embedded(this) ? new Thickness(4, 0, 4, 8) :
            stacked ? new Thickness(10, 6, 10, 10) : new Thickness(16, 12, 16, 16);
        ArrangeConnectionActions(width);
        DrawCard.Padding = stacked ? new Thickness(14, 10, 14, 10) : new Thickness(18, 16, 18, 16);

        Grid.SetRow(DrawResult, stacked ? 1 : 0);
        Grid.SetColumn(DrawResult, stacked ? 0 : 1);
        TopCard.Padding = stacked ? new Thickness(14, 8, 14, 8) : new Thickness(16, 12, 16, 12);
        DrawLayout.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        DrawResult.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(16, 0, 0, 0);

        if (!_floatToggledByUser)
        {
            _applyingFloatLayout = true;
            try { FloatConfiguration.IsExpanded = !stacked; }
            finally { _applyingFloatLayout = false; }
        }
    }
    private void ArrangeConnectionActions(double width)
    {
        bool below = width < 680;
        Grid.SetRow(Actions, below ? 1 : 0);
        Grid.SetColumn(Actions, below ? 0 : 1);
        Actions.Margin = below ? new Thickness(0, 8, 0, 0) : new Thickness(14, 0, 0, 0);
    }

    private void FloatConfigurationChanged(object sender, RoutedEventArgs e)
    {
        if (!_applyingFloatLayout && sender is Expander { IsLoaded: true }) _floatToggledByUser = true;
    }
    private void SetBadge(string text, string brushKey)
    {
        Connection.Text = text;
        Connection.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);
    }
    private void Render(SecRandomState? state)
    {
        if (state is { Error: null } && _lastKnownState?.ExecutablePath is { Length: > 0 } previousPath &&
            !string.Equals(previousPath, state.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            // A successful path save may still return the previous terminal operation slot.
            if (state.Operation is { Action: "quick-draw" } previous && IsFinalDraw(previous))
                _drawFromPreviousPath = previous.RequestId;
            _lastDrawOperation = _verifiedDraw = null;
            _winnerBeforeRejection = null;
            Message.Text = "";
            _verifiedDrawIsManualAbsence = false;
        }
        // The exact receipt is authoritative over later polls of an older operation slot.
        if (state is { Error: null, Operation: { Action: "quick-draw" } slot } && _verifiedDraw is { } verified && slot.RequestId == verified.RequestId)
        {
            if (!_verifiedDrawIsManualAbsence) state = state with { Operation = verified };
            else if (_drawIntent is null)
            {
                // A manually reconciled absence has no Host receipt. A later matching one may still arrive.
                if (IsFinalDraw(slot)) CompleteDraw(slot);
                else _drawIntent = new(slot.RequestId, FromSidebar: false, NeedsVerification: true, Observed: slot);
            }
        }
        _state = state;
        // A read-only check may temporarily take the snapshot's operation slot.
        if (state?.Operation is { State: "Unknown" } pending) _pendingReconciliation = pending;
        else if (state is not null && state.Operation is not { Action: "check", State: "Running" }) _pendingReconciliation = null;
        ObserveDrawStatus(state?.Error is null ? state?.Operation : null);

        if (state is not null && !_configurationPresented)
        {
            _configurationPresented = true;
            if (!ProgramConfiguration.IsKeyboardFocusWithin)
                ProgramConfiguration.IsExpanded = string.IsNullOrWhiteSpace(state.ExecutablePath) || state.Error is not null;
        }
        if (state is not null) _lastKnownState = state;
        if (state is { Error: null }) SyncProgramPath(state);

        RefreshView();
    }

    private void ObserveDrawStatus(SecRandomOperation? operation)
    {
        if (_drawIntent is { FromSidebar: false } intent)
        {
            if (operation is { Action: "quick-draw" } draw && draw.RequestId == intent.RequestId)
            {
                if (IsFinalDraw(draw)) CompleteDraw(draw);
                else _drawIntent = intent with { Observed = draw, ReceiptAbsent = false,
                    NeedsVerification = intent.NeedsVerification || draw.State != "Running" };
            }
            else _drawIntent = intent with { NeedsVerification = true };
        }
        else if (_drawIntent is null && operation is { Action: "quick-draw" } draw)
        {
            if (draw.State == "Unknown") _drawIntent = new(draw.RequestId, FromSidebar: false, NeedsVerification: true, Observed: draw);
            else if (IsFinalDraw(draw) && draw.RequestId != _drawFromPreviousPath) _lastDrawOperation = draw;
        }
    }

    private void RefreshView()
    {
        var state = _state;
        var display = state ?? _lastKnownState;
        var savedPath = display?.ExecutablePath;
        bool hasPath = !string.IsNullOrWhiteSpace(savedPath);
        var intent = _drawIntent;
        bool verifying = intent is { NeedsVerification: true };
        bool running = state?.Operation?.State == "Running" || intent is { NeedsVerification: false };
        bool uncertain = verifying || _pendingReconciliation is not null;
        bool ready = state is { Error: null, Connection: "Ready" };

        if (state is null) SetBadge("后台连接未确认，等待重新连接", "TeacherWarningBrush");
        else if (state.Error is { } error) SetBadge(error, "TeacherErrorBrush");
        else if (!hasPath) SetBadge("待设置程序位置", "TeacherWarningBrush");
        else if (ready) SetBadge("接口已就绪", "TeacherSuccessBrush");
        else if (state.Connection == "Unavailable") SetBadge("接口未就绪", "TeacherErrorBrush");
        else SetBadge("待检查接口", "TeacherWarningBrush");

        ProgramSummary.Text = string.IsNullOrWhiteSpace(savedPath)
            ? state is null ? "程序位置待核对" : "尚未设置程序位置"
            : (state is null ? "上次保存 · " : "") + Path.GetFileName(savedPath);
        ProgramSummary.ToolTip = savedPath;
        UpdateDraftNotice();
        ProgramSummary.Visibility = hasPath || state is null ? Visibility.Visible : Visibility.Collapsed;
        CheckedAt.Text = display?.CheckedAt is { } at ? $"上次检查 {at.ToLocalTime():MM-dd HH:mm}" : "";
        CheckedAt.Visibility = CheckedAt.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool hasConfigMessage = !uncertain && !string.IsNullOrWhiteSpace(ConfigurationMessage.Text);
        NextActionText.Text = state?.Operation is { Action: "check", State: "Running" } ? "正在检查连接…" :
            uncertain || hasConfigMessage ? "" : state switch
            {
                { Error: not null } => "核对程序位置与错误详情，恢复后再操作。",
                { Operation: { Action: "check", State: "Failed" } failed } => failed.Message,
                { ExecutablePath: not (null or ""), Connection: "Unchecked" or "Unavailable" } => "打开 SecRandom 后检查连接。",
                _ => ""
            };

        Actions.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        // Keep the check target anchored when a pending draw temporarily hides its neighbours.
        ConfigureButton.Visibility = uncertain ? Visibility.Hidden : Visibility.Visible;
        ArrangeConnectionActions(PageScroll.ActualWidth);
        ConfigureButton.Content = ProgramConfiguration.IsExpanded ? "收起位置" : "更改位置";
        ConfigSection.Visibility = ProgramConfiguration.IsExpanded && !uncertain ? Visibility.Visible : Visibility.Collapsed;
        if (uncertain) ConfigurationMessage.Visibility = Visibility.Collapsed;
        else ConfigurationMessage.ClearValue(VisibilityProperty);

        ConfigActions.IsEnabled = !_busy && !running && !uncertain && state is { Error: null };
        bool available = !_busy && !running && !uncertain && state is { ExecutablePath: not null, Error: null };
        OpenButton.IsEnabled = ShowFloatButton.IsEnabled = available;
        HideFloatButton.IsEnabled = DrawButton.IsEnabled = available && ready;
        CheckButton.IsEnabled = !_busy && !running && intent is not { FromSidebar: true } && state is { ExecutablePath: not null, Error: null };

        bool editorOpen = ProgramConfiguration.IsExpanded && !uncertain;
        bool checkIsPrimary = CheckButton.IsEnabled && !editorOpen &&
            (!uncertain && !ready || intent is null && _pendingReconciliation?.Action == "check");
        bool openIsPrimary = OpenButton.IsEnabled && !uncertain && !editorOpen && ready;
        CheckButton.Content = ready ? "重新检查" : "检查连接";
        CheckButton.Style = (Style)FindResource(checkIsPrimary ? "TeacherPrimary" : ready ? "TeacherQuiet" : "TeacherButton");
        OpenButton.Style = (Style)FindResource(openIsPrimary ? "TeacherPrimary" : "TeacherQuiet");
        OpenButton.Visibility = uncertain ? Visibility.Hidden : Visibility.Visible;

        CheckSidebarDrawButton.Visibility = verifying ? Visibility.Visible : Visibility.Collapsed;
        CheckSidebarDrawButton.IsEnabled = !_busy;
        bool canConfirmDraw = intent?.Observed?.State == "Unknown" || intent is { ReceiptAbsent: true };
        AcknowledgeButton.Visibility = (intent is not null ? canConfirmDraw : uncertain) ? Visibility.Visible : Visibility.Collapsed;
        AcknowledgeButton.IsEnabled = !_busy && (intent is not null
            ? intent.ReceiptAbsent || intent.Observed?.State == "Unknown" && state is { Error: null } && !running
            : state is { Error: null, Operation.State: "Unknown" });

        // A correlated draw takes precedence over the shared status slot, even during a connection check.
        var utility = intent is null && _pendingReconciliation is { Action: not "quick-draw" } other ? other : null;
        var lastDraw = _verifiedDraw ?? _lastDrawOperation;
        var operation = _pendingReconciliation ?? lastDraw
            ?? (state?.Operation is { Action: "quick-draw", State: "Running" } untrackedDraw ? untrackedDraw : null);
        PresentReceipt(utility, hasPath || operation is not null || intent is not null, hasPath && !uncertain);
        if (utility is not null) return;

        if (state?.Operation is { } latest)
        {
            if (latest.RequestId == _openRequest) ConfigurationMessage.Text = latest.Message;
            if (latest.RequestId == _floatRequest) FloatMessage.Text = latest.Message;
        }
        bool rejectedAfterWinner = intent is null && !uncertain && _winnerBeforeRejection is { } prior &&
            operation is { Winner: not null } && prior == operation.RequestId;
        OperationText.Text = verifying
            ? "本次闪抽待核实，不会自动重抽。\n" + (intent!.Observed?.State == "Running" ? "原请求仍在执行，请稍后重新核对。" :
                intent.ReceiptAbsent ? "后台当前没有原回执。请先在 SecRandom 核对抽取历史，再确认解除。" :
                state is null ? "后台恢复后可确认，也可到 SecRandom 核对抽取历史。" : "请查询本次结果，或到 SecRandom 查看抽取历史。")
            : intent is not null ? "正在等待本次闪抽结果…"
            : _pendingReconciliation is not null ? "本次闪抽待核实，请查看 SecRandom 抽取历史。"
            : rejectedAfterWinner && state is not null
            ? $"上次抽取时间 {operation!.UpdatedAt.ToLocalTime():MM-dd HH:mm:ss}"
            : operation is { } op
            ? (state is null ? "上次已确认的结果：\n" : "") +
                $"{op.UpdatedAt.ToLocalTime():MM-dd HH:mm:ss} · {StateName(op.State)}" +
                (op is { State: "Succeeded", Winner: not null } ? "" : "\n" + op.Message) +
                (op.ErrorCode is null ? "" : $"（{op.ErrorCode}）")
            : state is null ? "当前执行结果未知，请等待连接恢复。" : "尚未执行操作。";
        var displayedDraw = intent is null ? operation : intent.FromSidebar ? null : lastDraw;
        bool previousWinner = intent is not null || rejectedAfterWinner || state is not { Error: null } ||
            state.Operation is { Action: "quick-draw", State: "Running" };
        WinnerText.Text = displayedDraw?.Winner is { } winner
            ? (previousWinner ? "上次回执：" : "") + $"{winner.Name} · {winner.Id}" : "";
        bool confirmed = !uncertain && !previousWinner && displayedDraw is { State: "Succeeded", Winner: not null };
        PresentDrawResult(confirmed, uncertain || rejectedAfterWinner);
    }

    private void PresentDrawResult(bool confirmed, bool needsAttention)
    {
        WinnerText.FontSize = confirmed ? 30 : 14;
        ResultHeading.Text = confirmed ? "最近一次闪抽" : "执行结果";
        ResultHeading.Visibility = !confirmed && (needsAttention || WinnerText.Text.Length > 0 || _drawIntent is not null)
            ? Visibility.Collapsed : Visibility.Visible;
        ResultHeading.SetResourceReference(TextBlock.ForegroundProperty, confirmed ? "TeacherOnAccentBrush" : "TeacherMutedBrush");
        WinnerText.SetResourceReference(TextBlock.ForegroundProperty, confirmed ? "TeacherOnAccentBrush" : "TeacherMutedBrush");
        Message.SetResourceReference(TextBlock.ForegroundProperty, confirmed ? "TeacherOnAccentBrush" : "TeacherTextBrush");
        OperationText.SetResourceReference(TextBlock.ForegroundProperty, confirmed ? "TeacherOnAccentBrush" :
            needsAttention ? "TeacherWarningBrush" : "TeacherMutedBrush");
        DrawResult.Padding = confirmed ? new Thickness(16, 10, 16, 10) : new Thickness(12, 8, 12, 8);
        DrawResult.SetResourceReference(Border.BackgroundProperty, confirmed ? "TeacherAccentBrush" : "TeacherPageBrush");
        DrawResult.SetResourceReference(Border.BorderBrushProperty, confirmed ? "TeacherAccentBrush" :
            needsAttention ? "TeacherWarningBrush" : "TeacherLineBrush");
    }

    private bool SameInput(string? path) => string.Equals(Executable.Text.Trim(), path ?? "", StringComparison.OrdinalIgnoreCase);

    private bool PathConflict => _pathEdited && _state is { Error: null } current &&
        (_pathBaseRevision != current.Revision || !string.Equals(_basePath, current.ExecutablePath ?? "", StringComparison.OrdinalIgnoreCase));

    private void SyncProgramPath(SecRandomState state, bool adoptRevision = false, bool replaceInput = false)
    {
        if (_pathEdited && _pathBaseRevision.HasValue && !adoptRevision && !SameInput(state.ExecutablePath)) return;
        if (!adoptRevision && _pathBaseRevision != state.Revision) ConfigurationMessage.Text = "";
        _basePath = state.ExecutablePath ?? "";
        _pathBaseRevision = state.Revision;
        if (!replaceInput && _pathEdited && !SameInput(_basePath)) return;
        _pathEdited = false;
        if (Executable.Text == _basePath) return;
        _syncingPath = true;
        try { Executable.Text = _basePath; }
        finally { _syncingPath = false; }
    }

    private void UseSavedPathClicked(object sender, RoutedEventArgs e) => ResolvePathConflict(true);
    private void KeepDraftClicked(object sender, RoutedEventArgs e) => ResolvePathConflict(false);
    private void ResolvePathConflict(bool replaceInput)
    {
        if (!PathConflict || !PathConflictActions.IsEnabled || _state is not { } current) return;
        SyncProgramPath(current, adoptRevision: true, replaceInput: replaceInput);
        ConfigurationMessage.Text = "";
        RefreshView();
        Executable.Focus();
    }

    private void UpdateDraftNotice()
    {
        bool uncertain = _drawIntent is { NeedsVerification: true } || _pendingReconciliation is not null;
        string? savedPath = (_state ?? _lastKnownState)?.ExecutablePath;
        string draft = Executable.Text.Trim();
        bool changed = !uncertain && _pathEdited;
        bool conflict = changed && PathConflict;
        PathConflictActions.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        PathConflictActions.IsEnabled = !_busy && _state?.Operation?.State != "Running";
        bool canSave = changed && !conflict && draft.Length > 0 && _state is { Error: null };
        SaveProgramButton.IsEnabled = canSave;
        SaveProgramButton.Style = (Style)FindResource(canSave ? "TeacherPrimary" : "TeacherButton");
        BrowseProgramButton.Style = (Style)FindResource(draft.Length > 0 ? "TeacherButton" : "TeacherPrimary");
        DraftNotice.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        DraftNotice.Text = !changed ? "" : _state is not { Error: null } ? "当前程序位置待确认，已保留输入内容。" :
            conflict ? $"后台已更新程序位置。已保留输入，请核对后再保存。当前使用 {(string.IsNullOrWhiteSpace(savedPath) ? "未设置" : savedPath)}" :
            string.IsNullOrWhiteSpace(savedPath) ? "请先保存位置，再检查接口。" :
            ProgramConfiguration.IsExpanded ? $"位置修改尚未保存。当前使用 {savedPath}" : "位置修改尚未保存，仍使用原程序。";
    }

    private static string StateName(string state) => state switch
    { "Running" => "正在执行", "Succeeded" => "已完成", "Failed" => "未完成", "Unknown" => "结果待核实", "Acknowledged" => "已核实", _ => "未知" };
    private async Task<HostResponse> RequestAsync(string capability, string? path = null, SecRandomCommand? command = null,
        Guid? requestId = null, Guid? operationId = null, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, requestId ?? Guid.NewGuid(), capability,
            ExecutablePath: path, ExpectedRevision: path is not null ? _pathBaseRevision : command is not null ? _state?.Revision ?? 0 : null,
            OperationId: operationId, SecRandom: command), deadline.Token);
    }
    private async Task PollAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            if (CanPoll())
            {
                long generation = _generation;
                try
                {
                    var response = await RequestAsync("secrandom.status");
                    if (generation == _generation && CanPoll()) Render(response.Outcome == "Succeeded" ? response.SecRandom : null);
                }
                catch (Exception e) when (IsConnectionError(e))
                { if (generation == _generation && CanPoll()) Render(null); }
            }
            try { await Task.Delay(800, _lifetime.Token); } catch (OperationCanceledException) { break; }
        }
    }
    private bool CanPoll() => !_closing && !_busy && WorkspacePanel.Visible(this) &&
        WorkspacePanel.DialogOwner(this).WindowState != WindowState.Minimized;
    private async Task RunAsync(string? action = null, bool save = false, Guid? acknowledge = null)
    {
        if (_closing || _busy || _state is null || action == "quick-draw" && !DrawButton.IsEnabled) return;
        if ((_pendingReconciliation is not null || _drawIntent is not null) && action is not ("check" or "acknowledge")) return;
        if (save && (!SaveProgramButton.IsEnabled || PathConflict || !_pathEdited)) return;
        long submittedEdit = _pathEditSequence;
        string? submittedPath = save ? Executable.Text.Trim() : null;
        var utilityAck = acknowledge is not null && _drawIntent is null ? _pendingReconciliation : null;
        if (utilityAck is not null) _recoveryError = null;
        var feedback = (utilityAck?.Action ?? action) switch {
            "show-float" or "hide-float" => FloatMessage,
            "open" or "check" => ConfigurationMessage,
            _ => save || utilityAck is not null ? ConfigurationMessage : Message
        };
        if (feedback == FloatMessage) _floatRequest = null;
        if (feedback == ConfigurationMessage) _openRequest = null;
        if (action == "check") feedback.Text = "";
        Guid? drawRequestId = null;
        if (action == "quick-draw")
        {
            drawRequestId = Guid.NewGuid();
            _drawIntent = new(drawRequestId.Value, FromSidebar: false);
            feedback.Text = "";
        }
        _generation++;
        _busy = true; RefreshView();
        try
        {
            var response = await RequestAsync(save ? "secrandom.config.set" : "secrandom.command", submittedPath,
                save ? null : new(action!, acknowledge), requestId: drawRequestId);
            if (response.Outcome is "Accepted" or "Succeeded")
            {
                if (action == "open") _openRequest = response.RequestId;
                if (action is "show-float" or "hide-float") _floatRequest = response.RequestId;
            }
            if (save && response.Outcome == "Succeeded" && response.SecRandom is { Error: null, ExecutablePath: not null } saved)
            {
                bool unchanged = submittedEdit == _pathEditSequence;
                _pathEdited = !unchanged;
                SyncProgramPath(saved, adoptRevision: true, replaceInput: unchanged);
                if (unchanged) ProgramConfiguration.IsExpanded = false;
            }
            if (drawRequestId is { } drawId)
            {
                if (response.Outcome == "Rejected" && MatchingDraw(response, drawId) is null)
                {
                    // The rejection may carry the previous winner in the Host's shared operation slot.
                    var previous = response.SecRandom?.Operation is { Action: "quick-draw", Winner: not null } prior
                        ? prior : _lastDrawOperation;
                    _winnerBeforeRejection = (_verifiedDraw ?? previous)?.RequestId;
                    _drawIntent = null;
                    feedback.Text = response.Message;
                    SidebarDrawVerified?.Invoke(new(SidebarDrawState.Failed, response.Message, drawId));
                }
                else if (response.Outcome is not ("Accepted" or "Succeeded"))
                    _drawIntent = _drawIntent! with { NeedsVerification = true };
            }
            else if (utilityAck is not null && response.Outcome != "Succeeded")
                _recoveryError = (utilityAck.RequestId, response.Message);
            else feedback.Text = save && submittedEdit != _pathEditSequence ? "" :
                action == "check" && response.Outcome == "Accepted" ? "" : response.Message;
            // For acknowledgements, the correlated response confirms the original ID in the command.
            if (action == "acknowledge" && acknowledge is { } id && _drawIntent?.RequestId == id && response.Outcome == "Succeeded")
                MarkDrawReconciled(id);
            Render(response.SecRandom);
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            if (utilityAck is not null) _recoveryError = (utilityAck.RequestId, "未能确认是否已解除限制。");
            else feedback.Text = drawRequestId is not null ? "" : action is "show-float" or "hide-float" ? "未收到回执，请核对 SecRandom 浮窗。" :
                save || action is "check" or "open" ? "未收到回执，请等后台恢复后核对当前状态。" :
                "未能确认是否已解除限制，请等后台恢复后查看。";
            Render(null);
        }
        finally { _busy = false; RefreshView(); }
    }
    private void ConfigureClicked(object sender, RoutedEventArgs e)
    {
        ProgramConfiguration.IsExpanded = !ProgramConfiguration.IsExpanded;
        _configurationPresented = true;
        RefreshView();
        if (ProgramConfiguration.IsExpanded) { Executable.BringIntoView(); Executable.Focus(); }
    }

    private void ExecutableChanged(object sender, TextChangedEventArgs e)
    {
        if (BrowseProgramButton is null || SaveProgramButton is null) return;
        if (!_syncingPath)
        {
            _pathEditSequence++;
            _pathEdited = !SameInput(_basePath) || PathConflict;
            if (_state is { Error: null } current && SameInput(current.ExecutablePath))
                SyncProgramPath(current);
            ConfigurationMessage.Text = "";
        }
        UpdateDraftNotice();
    }
    private void BrowseClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 SecRandom V3", Filter = "SecRandom V3|SecRandomLauncher.exe;SecRandom.Desktop.exe", CheckFileExists = true };
        if (dialog.ShowDialog(WorkspacePanel.DialogOwner(this)) == true) Executable.Text = dialog.FileName;
    }
    private void DiscoverClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\secrandom\shell\open\command");
            string? line = key?.GetValue("") as string;
            int end = line?.StartsWith('"') == true ? line.IndexOf('"', 1) : -1;
            if (end <= 1) { ConfigurationMessage.Text = "没有找到带引号的 SecRandom URL 登记，请浏览选择程序。"; return; }
            Executable.Text = line![1..end]; ConfigurationMessage.Text = "已填入 URL 登记位置；请核对后保存。";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { ConfigurationMessage.Text = "无法读取 URL 登记，请浏览选择程序。"; }
    }
    private async void SaveClicked(object sender, RoutedEventArgs e) => await RunAsync(save: true);
    private async void OpenClicked(object sender, RoutedEventArgs e) => await RunAsync("open");
    private async void ShowFloatClicked(object sender, RoutedEventArgs e) => await RunAsync("show-float");
    private async void HideFloatClicked(object sender, RoutedEventArgs e) => await RunAsync("hide-float");
    private async void CheckClicked(object sender, RoutedEventArgs e) => await RunAsync("check");
    private async void DrawClicked(object sender, RoutedEventArgs e)
    {
        if (DrawButton.IsEnabled) await RunAsync("quick-draw");
    }

    private sealed record RecoveryCopy(string Title, string Instruction, string Button, string Question, string Effect);

    private static RecoveryCopy RecoveryFor(string action) => action switch
    {
        "check" => new("上次连接检查中断", "请重新检查连接，核对上方的连接状态。", "已核对连接",
            "已核对连接状态？", "解除后可以继续操作，连接状态以最新检查为准。"),
        "open" => new("打开点名页的结果待核实", "请查看 SecRandom 是否已打开点名页。", "已核对点名页",
            "已核对点名页？", "解除后可以继续操作，不会再次打开点名页。"),
        "show-float" => new("显示浮窗的结果待核实", "请查看屏幕上是否已出现 SecRandom 浮窗。", "已核对浮窗",
            "已核对浮窗状态？", "解除后可以继续操作，不会再次显示浮窗。"),
        "hide-float" => new("隐藏浮窗的结果待核实", "请查看 SecRandom 浮窗是否已隐藏。", "已核对浮窗",
            "已核对浮窗状态？", "解除后可以继续操作，不会再次隐藏浮窗。"),
        "quick-draw" => new("本次闪抽待核实", "请查看 SecRandom 抽取历史。", "已查过抽取历史",
            "已核对本次抽取结果？", "解除后可再次闪抽，不会自动重抽。"),
        _ => new("上次操作待核实", "请在 SecRandom 中核对上次操作。", "已核对上次操作",
            "已核对上次操作？", "解除后可以继续操作，不会重复执行上次操作。")
    };

    private void PresentReceipt(SecRandomOperation? utility, bool showDraw, bool showFloat)
    {
        // Keep a single confirmation and tab order. A collapsed expander must not hide recovery.
        bool floating = utility?.Action is "show-float" or "hide-float";
        var target = utility is null ? DrawResult : floating ? FloatRecovery : ConnectionRecovery;
        bool dismiss = _confirmingReceipt is not null && _confirmingReceipt != PendingReceipt;
        bool restoreFocus = ReceiptBody.IsKeyboardFocusWithin && (dismiss || ReceiptBody.Parent != target);
        if (dismiss) DismissReceiptConfirmation();
        if (ReceiptBody.Parent is Border previous && previous != target)
        {
            previous.Child = null;
            target.Child = ReceiptBody;
        }
        ConnectionRecovery.Visibility = target == ConnectionRecovery ? Visibility.Visible : Visibility.Collapsed;
        FloatRecovery.Visibility = floating ? Visibility.Visible : Visibility.Collapsed;
        FloatConfiguration.Visibility = floating ? Visibility.Collapsed : Visibility.Visible;
        FloatSection.Visibility = floating || showFloat ? Visibility.Visible : Visibility.Collapsed;
        DrawCard.Visibility = utility is null && showDraw ? Visibility.Visible : Visibility.Collapsed;
        if (_recoveryError?.Id != utility?.RequestId) _recoveryError = null;

        var copy = RecoveryFor(utility?.Action ?? "quick-draw");
        AcknowledgeButton.Content = copy.Button;
        AutomationProperties.SetName(AcknowledgeButton, copy.Button + "，" + copy.Title);
        AutomationProperties.SetName(ConfirmReceipt, "确认解除，" + copy.Title);
        ConfirmTitle.Text = copy.Question;
        ConfirmHint.Text = _drawIntent is { ReceiptAbsent: true }
            ? "将再次查询本次结果。若仍无记录，仅在本机解除限制，不会自动重抽。" : copy.Effect;
        if (utility is not null)
        {
            Message.Visibility = Visibility.Collapsed;
            ResultHeading.Text = copy.Title;
            ResultHeading.Visibility = Visibility.Visible;
            ResultHeading.SetResourceReference(TextBlock.ForegroundProperty, "TeacherWarningBrush");
            OperationText.SetResourceReference(TextBlock.ForegroundProperty, "TeacherTextBrush");
            var instruction = _state is not { Error: null } ? "后台恢复后可继续核对。" :
                utility.Action == "check" && _state.CheckedAt > utility.UpdatedAt
                    ? "已重新检查连接。请核对上方的连接状态。" : copy.Instruction;
            OperationText.Text = _recoveryError is { } failure ? failure.Message + "\n" + instruction : instruction;
            WinnerText.Text = "";
        }
        else Message.ClearValue(VisibilityProperty);
        if (restoreFocus)
        {
            // Reparenting detaches the focused visual. Wait for the new section to be loaded.
            var expected = PendingReceipt;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!PageScroll.IsVisible || !WorkspacePanel.DialogOwner(this).IsActive ||
                    _confirmingReceipt is not null || PendingReceipt != expected) return;
                if (expected is not null) AcknowledgeButton.Focus();
                else if (CheckButton.IsEnabled) CheckButton.Focus();
            });
        }
    }

    private readonly record struct ReceiptKey(Guid Id, string Action, bool Absent, Guid? PendingOperation);
    private ReceiptKey? _confirmingReceipt;

    // A refresh may replace the request or discover a receipt while the teacher is reviewing it.
    private ReceiptKey? PendingReceipt =>
        AcknowledgeButton.Visibility != Visibility.Visible || !AcknowledgeButton.IsEnabled ? null :
        _drawIntent is { } draw ? new(draw.RequestId, "quick-draw", draw.ReceiptAbsent, _pendingReconciliation?.RequestId) :
        _state?.Operation is { State: "Unknown" } operation ? new(operation.RequestId, operation.Action, false, operation.RequestId) : null;

    private void AcknowledgeClicked(object sender, RoutedEventArgs e)
    {
        if (!AcknowledgeButton.IsVisible || PendingReceipt is not { } receipt) return;
        _confirmingReceipt = receipt;
        ReceiptDetails.Visibility = Visibility.Collapsed;
        ConfirmReceiptPanel.Visibility = Visibility.Visible;
        CancelReceipt.Focus();
        ConfirmReceiptPanel.BringIntoView();
    }

    private void DismissReceiptConfirmation()
    {
        _confirmingReceipt = null;
        ConfirmReceiptPanel.Visibility = Visibility.Collapsed;
        ReceiptDetails.Visibility = Visibility.Visible;
    }

    private void CancelReceiptClicked(object sender, RoutedEventArgs e)
    {
        DismissReceiptConfirmation();
        AcknowledgeButton.Focus();
    }

    private async void ConfirmReceiptClicked(object sender, RoutedEventArgs e)
    {
        var receipt = _confirmingReceipt;
        if (!ConfirmReceiptPanel.IsVisible) return;
        DismissReceiptConfirmation();
        if (receipt is not { } original || original != PendingReceipt) return;
        if (original.Absent) await VerifySidebarDrawAsync(confirmMissing: true);
        else await RunAsync("acknowledge", acknowledge: original.Id);
    }
}
