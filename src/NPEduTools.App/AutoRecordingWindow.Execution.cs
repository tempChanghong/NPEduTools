using System.Windows;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private bool _automaticChanging;
    private RecordingExecution[] _recordRows = [];
    private int _recordFilter;
    private int _recordAttention;
    private CancellationTokenSource? _recovery;
    private string? _recoveredVideo;
    internal sealed record PartialRecoveryReceipt(string OutputFile, bool IsPartial, string[] SkippedParts);
    internal Func<string, CancellationToken, Task<PartialRecoveryReceipt>> RecoverParts { get; set; } = RecoverAvailableAsync;
    private sealed record ExecutionRow(string TimeAndSubject, string Outcome, string Reason, string? Video,
        string? Recovery, RecordingExecution? RecoverySource = null, Guid? ExportableSession = null, Guid? RecheckSession = null, Guid? Session = null)
    {
        public string OpenError { get; init; } = "";
        public string Location => Video is not null ? "原视频：" + Video : Recovery is not null ? "保留片段：" + Recovery : "";
        public string? Folder => Video is not null ? Path.GetDirectoryName(Video) : Recovery;
        public bool HasVideo => !string.IsNullOrWhiteSpace(Video);
        public bool HasFolder => !string.IsNullOrWhiteSpace(Folder);
        public bool HasLocation => Location.Length > 0;
        public bool CanRecover => RecoverySource is not null && Recovery is not null;
        public bool CanExportShare => ExportableSession.HasValue;
        public bool CanRecheck => RecheckSession.HasValue;
        public string RecoveryActionName => $"仅恢复可用片段，{TimeAndSubject}";
        public string ShareActionName => $"导出分享副本，{TimeAndSubject}";
        public string RecheckActionName => $"检查保存位置，{TimeAndSubject}";
        public string FolderActionName => $"{FolderAction}，{TimeAndSubject}";
        public string FolderAction => Video is not null ? "打开原视频文件夹" : Outcome is "录课中断" or "结果待核对" ? "检查保留片段" : "打开保留片段";
        public override string ToString() => string.Join("\n", TimeAndSubject, Outcome, Reason, Location);
    }
    private void RecordFilterChanged(object sender, SelectionChangedEventArgs e)
    { _recordFilter = RecordFilter.SelectedIndex; RefreshRecordRows(); }
    private void RecordSearchChanged(object sender, TextChangedEventArgs e)
    {
        ClearRecordSearch.Visibility = RecordSearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshRecordRows();
    }

    private void ClearRecordSearchClicked(object sender, RoutedEventArgs e)
    {
        RecordSearch.Clear();
        RecordSearch.Focus();
    }

    private void ClearRecordFiltersClicked(object sender, RoutedEventArgs e)
    {
        RecordFilter.SelectedIndex = 0;
        RecordSearch.Clear();
        RecordSearch.Focus();
    }

    private static string HistoryLabel(RecordingExecution entry) =>
        $"{entry.Subject} · {entry.Date:yyyy-MM-dd} {entry.Start:HH:mm}";

    private static bool MatchesSearch(RecordingExecution entry, string query)
    {
        if (HistoryLabel(entry).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            PhaseLabel(entry).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.Reason?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;

        var source = HistorySource(entry);
        string? leaf = source.Video is not null ? Path.GetFileName(source.Video) :
            Path.GetFileName(source.Recovery?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return leaf?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void RefreshRecordRows(bool polling = false)
    {
        if (RealEvents is null || RealEventsEmpty is null) return;
        static bool NeedsAttention(RecordingExecution entry) =>
            entry.Phase is "Failed" or "Interrupted" or "Unconfirmed" or "Conflict" or "Missed" ||
            entry.Phase == "Skipped" && !HasTeacherSkip(entry);
        string query = RecordSearch.Text.Trim();
        var matches = query.Length == 0 ? _recordRows : _recordRows.Where(e => MatchesSearch(e, query)).ToArray();
        var rows = matches.Where(e => _recordFilter switch
        {
            1 => NeedsAttention(e),
            2 => e.Phase == "Recorded",
            3 => HasTeacherSkip(e),
            _ => true
        }).ToArray();
        _recordAttention = _recordFilter == 0 ? matches.Count(NeedsAttention) : 0;
        var visible = rows.Select(HistoryRow).ToArray();
        var position = UpdateHistoryRows(visible, polling);
        RefreshHistoryStatus();
        RefreshHistoryFeedback();
        UpdateMediaActionAvailability();
        if (position is not null) RestoreHistoryPosition(position);
        else if (!polling) HistoryScroll?.ScrollToTop();
    }

    private void RefreshHistoryStatus()
    {
        int count = RealEvents.Items.Count;
        bool cached = !_realRecording.AutomaticAvailable && _recordRows.Length > 0;
        HistoryWaiting.Visibility = cached ? Visibility.Visible : Visibility.Collapsed;
        string total = cached ? $"上次读取 {_recordRows.Length} 条" : $"共 {count} 条";
        if (cached && (_recordFilter != 0 || !string.IsNullOrWhiteSpace(RecordSearch.Text)))
            HistoryCount.Text = $"{total} · 匹配 {count} 条";
        else if (count == 0) HistoryCount.Text = "";
        else HistoryCount.Text = _recordAttention > 0 ? $"{total} · {_recordAttention} 条需要处理" : total;
        RealEventsEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool noMatch = count == 0 && _recordRows.Length > 0;
        ClearRecordFilters.Visibility = noMatch ? Visibility.Visible : Visibility.Collapsed;
        RecordEmptySymbol.Visibility = noMatch ? Visibility.Collapsed : Visibility.Visible;
        if (count > 0) return;
        RealEventsEmpty.Text = _realRecording.AutomaticRead switch
        {
            AutomaticReadState.Pending => "正在读取自动录课记录…",
            AutomaticReadState.Unavailable when cached => "上次读取的记录中没有匹配项",
            AutomaticReadState.Unavailable => "暂时无法读取自动录课记录",
            _ when noMatch => "最近的记录中没有匹配项",
            _ when !string.IsNullOrWhiteSpace(_realRecording.Automatic.Error) => "暂时无法确认是否有自动录课记录",
            _ => "暂无自动录课记录"
        };
        HistoryHint.Text = _realRecording.AutomaticRead == AutomaticReadState.Unavailable && !cached
            ? "连接恢复后会自动更新。" : "";
        HistoryHint.Visibility = HistoryHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private static ExecutionRow LatestResult(RecordingState state) => new("", "", state.Message,
        state.Phase == "Saved" && !string.IsNullOrWhiteSpace(state.OutputFile) ? state.OutputFile : null,
        state.Phase == "Failed" && !string.IsNullOrWhiteSpace(state.RecoveryDirectory) ? state.RecoveryDirectory : null);
    private RecordingState? _selectedRecording;

    internal void SelectRecordingResult(RecordingState? result)
    {
        _selectedRecording = result is { Phase: "Failed" } || result is { Phase: "Saved" } && !string.IsNullOrWhiteSpace(result.OutputFile)
            ? result : null;
        RenderRecordingResult(_realRecording.State);
        if (_selectedRecording is not null && LatestRecordingTitle.IsVisible) LatestRecordingTitle.Focus();
    }

    private void ShowCurrentRecordingClicked(object sender, RoutedEventArgs e)
    {
        SelectRecordingResult(null);
        LatestRecordingTitle.Focus();
    }

    private void RenderRecordingResult(RecordingState current)
    {
        // Keep the selected file and its buttons together even if the next lesson starts.
        var state = _selectedRecording ?? current;
        bool confirmed = _selectedRecording is not null || _realRecording.StateAvailable;
        bool selectedEarlier = _selectedRecording is not null && (state != current || !_realRecording.StateAvailable);
        var result = LatestResult(state);
        RefreshLatestOpenError(state, result);
        LatestRecording.Text = confirmed ? state.Message : "本次录制状态未确认。";
        if (confirmed && state.Phase == "Unconfirmed")
            LatestRecording.Text = state.Control?.Owner == "Manual" ? "本次录课结果待核对，请检查保存位置。" : "本次录课结果待核对，请查看下方记录。";
        if (confirmed && state.Phase == "Saved" && !result.HasVideo)
            LatestRecording.Text = "未收到视频位置，请核对保存结果。";
        if (confirmed && state.Phase == "Failed" && !string.IsNullOrWhiteSpace(state.Error) && state.Error != state.Message)
            LatestRecording.Text += " · " + state.Error;
        LatestRecording.SetResourceReference(TextBlock.ForegroundProperty,
            !confirmed || state.Phase == "Unconfirmed" || state.Phase == "Saved" && !result.HasVideo ? "TeacherWarningBrush" :
            state.Phase == "Failed" ? "TeacherErrorBrush" : result.HasVideo ? "TeacherSuccessBrush" : "TeacherTextBrush");
        LatestRecordingTitle.Text = !confirmed ? (result.HasLocation ? "上次保存位置" : "录制状态") :
            result.Video is { } video ? Path.GetFileName(video) :
            result.Recovery is not null ? "保留片段" : state.Phase == "Failed" ? "录课未完成" : "当前录制状态";
        LatestRecordingPath.Text = result.Video ?? result.Recovery ?? "";
        LatestRecordingPath.Visibility = result.HasLocation ? Visibility.Visible : Visibility.Collapsed;
        LatestContext.Text = selectedEarlier ? "所选录课" : "最近一次录课";
        ShowCurrentRecording.Content = _realRecording.StateAvailable && current.Active ? "查看当前录课 ›" : "查看最新状态 ›";
        ShowCurrentRecording.Visibility = selectedEarlier ? Visibility.Visible : Visibility.Collapsed;
        LatestContext.Visibility = selectedEarlier || result.HasLocation && confirmed ? Visibility.Visible : Visibility.Collapsed;
        OpenLatestVideo.Visibility = result.HasVideo ? Visibility.Visible : Visibility.Collapsed;
        OpenLatestFolder.Visibility = result.HasFolder ? Visibility.Visible : Visibility.Collapsed;
        OpenLatestVideo.IsEnabled = result.HasVideo;
        OpenLatestFolder.IsEnabled = result.HasFolder;
        OpenLatestFolder.Content = result.Recovery is not null ? "打开保留片段" : "打开原视频文件夹";
    }

    private void RecordingChanged(RecordingState state)
    {
        RenderRecordingResult(state);
        if (!_sendingRecheck && _recheck is not null) ResolveRecheck();
        var owner = _realRecording.StateAvailable && state.Control is { SessionId: var id } && id != Guid.Empty
            ? state.Control.Owner : null;
        bool known = owner is "Manual" or "Automatic";
        StopTarget.Text = known ? HomeRecordingPresentation.Owner(state) + (state.Phase == "Paused" ? "已暂停" : "") : "来源待确认";
        System.Windows.Automation.AutomationProperties.SetName(StopCurrent, known
            ? $"{StopTarget.Text}，停止并保存" : "录课状态待核对，暂时无法停止");
        StopScope.Visibility = state.Active && owner == "Automatic" ? Visibility.Visible : Visibility.Collapsed;
        StopCurrent.Visibility = state.Active ? Visibility.Visible : Visibility.Collapsed;
        StopCurrent.IsEnabled = known && state.Active && !state.Busy;
        if (_realRecording.StateAvailable && state.Active) CancelShareExport(nextRecording: true);
        UpdateMediaActionAvailability();
        RefreshAutomaticControls();
    }
    private void CancelRecoveryClicked(object sender, RoutedEventArgs e) => _recovery?.Cancel();
    private void RecoverAvailableClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ExecutionRow { RecoverySource: { } selected, Recovery: { } directory } row } source)
            return;
        bool Current() => _recordRows.Contains(selected) && !_shutdown && MediaActionIdle &&
            (!_realRecording.StateAvailable || !_realRecording.State.Active);
        var lesson = new Lesson(selected.SessionId, row.TimeAndSubject);
        void Invalidated()
        {
            ResetRecoveryResult(lesson);
            ShowLessonFeedback(RecoveryFeedback, lesson, _realRecording.StateAvailable && _realRecording.State.Active
                ? "当前录课尚未结束，请保存后恢复片段。" : "录课记录或处理状态已更新，请重新选择要恢复的课程。", "TeacherWarningBrush");
        }

        RecoveryReview.Open(source, HistoryOverview,
            new("仅恢复可用片段", row.TimeAndSubject, $"保留位置　{directory}",
                "可读片段将另存为新视频。缺失或损坏的片段会被跳过，恢复的视频可能不完整。", "另存恢复视频"),
            Current, Invalidated, () => RecoverRecordingAsync(directory, lesson));
    }

    private async Task RecoverRecordingAsync(string directory, Lesson lesson)
    {
        using var recovery = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(recovery.Token, _lifetime.Token);
        // The worker can verify input and output for ten minutes each, with two minutes for remuxing.
        deadline.CancelAfter(TimeSpan.FromMinutes(23));
        _recovery = recovery;
        UpdateMediaActionAvailability();
        ResetRecoveryResult(lesson);
        CancelRecovery.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(CancelRecovery, "取消片段恢复，" + lesson.Label);
        ShowLessonFeedback(RecoveryFeedback, lesson, "正在检查并恢复片段…", "SettingsSecondaryText");
        RecoveryFeedback.BringIntoView();
        try
        {
            var receipt = await RecoverParts(directory, deadline.Token);
            if (_shutdown) return;
            deadline.Token.ThrowIfCancellationRequested();
            _recoveredVideo = receipt.OutputFile;
            if (receipt.IsPartial)
                SetRecoveryDetails(lesson, PartPreview("已跳过", receipt.SkippedParts, receipt.SkippedParts.Length));
            ShowLessonFeedback(RecoveryFeedback, lesson, receipt.IsPartial
                ? $"已部分恢复，跳过 {receipt.SkippedParts.Length} 段。"
                : "已恢复清单中的全部片段。", receipt.IsPartial ? "TeacherWarningBrush" : "TeacherSuccessBrush");
            System.Windows.Automation.AutomationProperties.SetName(OpenRecoveredVideo,
                (receipt.IsPartial ? "打开部分恢复的视频，" : "打开恢复视频，") + lesson.Label);
            OpenRecoveredVideo.ToolTip = receipt.OutputFile;
            OpenRecoveredVideo.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!_shutdown) ShowLessonFeedback(RecoveryFeedback, lesson, recovery.IsCancellationRequested ? "恢复已取消。" : "恢复超时，请检查保留片段和保存位置。", "TeacherWarningBrush");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException or JsonException or ArgumentException or NotSupportedException)
        {
            if (!_shutdown) await ShowRecoveryFailureAsync(lesson, directory, error);
        }
        finally
        {
            _recovery = null;
            if (!_shutdown)
            {
                CancelRecovery.Visibility = Visibility.Collapsed;
                UpdateMediaActionAvailability();
            }
        }
    }
    private static bool CanOfferRecovery(RecordingExecution entry) => entry.HasRecoverableParts &&
        entry.Phase is ("Failed" or "Interrupted" or "Unconfirmed") &&
        !string.IsNullOrWhiteSpace(entry.RecoveryDirectory) && Path.IsPathFullyQualified(entry.RecoveryDirectory);
    // The Host may not have found the recovery directory yet. Rechecking must stay
    // available for every pending result so a late volume can be probed again.
    private static bool CanOfferRecheck(RecordingExecution entry) => entry.Phase is "Unconfirmed" or "Interrupted";
    private static async Task<PartialRecoveryReceipt> RecoverAvailableAsync(string directory, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidDataException("无法确认保留片段的位置。");
        cancellationToken.ThrowIfCancellationRequested();
        string executable = Path.Combine(AppContext.BaseDirectory, "Recorder", "NPEduTools.Recorder.exe");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("--recover-partial");
        info.ArgumentList.Add(directory);
        using var process = Process.Start(info) ?? throw new IOException("无法启动录制恢复组件。");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            throw;
        }
        string details = (await errors).Trim();
        string json = await output;
        if (process.ExitCode == RecordingContract.RecorderBusyExitCode)
            throw new IOException("录制组件正忙，请等当前录制或恢复结束后重试。");
        if (process.ExitCode != 0)
            throw ReadRecoveryFailure(json, details);
        return ReadRecoveryReceipt(directory, json);
    }
    private static PartialRecoveryReceipt ReadRecoveryReceipt(string directory, string json)
    {
        var receipt = JsonSerializer.Deserialize<PartialRecoveryReceipt>(json, RecordingContract.Json);
        if (receipt is null || string.IsNullOrWhiteSpace(receipt.OutputFile) || !Path.IsPathFullyQualified(receipt.OutputFile) ||
            !string.Equals(Path.GetExtension(receipt.OutputFile), ".mp4", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(receipt.OutputFile)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), StringComparison.OrdinalIgnoreCase) ||
            receipt.SkippedParts is null || receipt.IsPartial != (receipt.SkippedParts.Length > 0) ||
            receipt.SkippedParts.Length > 9999 || !receipt.SkippedParts.All(IsPartName) ||
            receipt.SkippedParts.Distinct().Count() != receipt.SkippedParts.Length)
            throw new InvalidDataException("恢复组件未返回可确认的视频位置。");
        return receipt;
    }
    internal Action<string> OpenRecordingPath { get; set; } =
        path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private void StopCurrentClicked(object sender, RoutedEventArgs e)
    {
        SetAutomaticFeedback(null);
        AutomaticRecordingReview.ReviewStop(AutomaticReview, StopCurrent, AutomaticActions, _realRecording, message => SetAutomaticFeedback(message));
    }
    private void AutomaticChanged(AutomaticRecordingState state)
    {
        bool confirmed = _realRecording.AutomaticAvailable;
        var notice = HomeRecordingPresentation.AutomaticNotice(state, confirmed, _realRecording.AutomaticRestartNeedsEnable);
        HomeRecordingPresentation.ShowNotice(AutoRecordingNotice, AutoRecordingNoticeTitle, AutoRecordingNoticeDetail, notice);
        RealStatus.Text = !confirmed ? "录制后台连接中断或尚未确认" : notice is null || state.NextState == "Unknown" ? state.Message :
            state.Enabled ? "自动录课已开启" : "自动录课未开启";
        bool hasBackendError = confirmed && !string.IsNullOrWhiteSpace(state.Error);
        if (hasBackendError)
            RealStatus.Text += " · " + state.Error;
        RealStatus.Visibility = notice is null || hasBackendError ? Visibility.Visible : Visibility.Collapsed;
        ToggleReal.Content = state.Enabled ? "关闭自动录课" : "开启自动录课";
        ToggleReal.SetResourceReference(StyleProperty, state.Enabled ? "TeacherButton" : "TeacherPrimary");
        ToggleReal.ToolTip = state.SuspendedByMode ? "课堂模式暂停仍然有效；开启总开关不会解除暂停。" : "使用已保存的录制设置，按计划和学校时间执行。";

        // Connection changes can arrive with identical rows. Keep the list and its selection intact.
        if (RealEvents.ItemsSource is null || !_recordRows.SequenceEqual(state.Recent))
        {
            _recordRows = state.Recent;
            PruneHistoryOpenErrors();
            RefreshRecordRows(polling: true);
        }
        else RefreshHistoryStatus();
        // RecordingClient publishes history before it updates StateAvailable on reconnect.
        if (!_sendingRecheck && _recheck is not null && _realRecording.StateAvailable) ResolveRecheck();
        RefreshAutomaticControls();
    }
    private bool SkippedToday => _realRecording.Automatic is { NextState: "SkippedToday" } ||
        _realRecording.Automatic.SkipDate is { } skipped && skipped == _today;

    private void RefreshAutomaticControls()
    {
        if (_ready && DatedOpen) RefreshDatedTarget();
        RefreshLedger();
        ToggleReal.IsEnabled = !_automaticChanging && _realRecording.StateAvailable && _realRecording.AutomaticAvailable;
        if (RefreshSkippedLessons()) Render();
        else if (_ready && CourseEditor.Visibility == Visibility.Visible && _automaticPlanNote != AutomaticPlanNote())
            RefreshDayOverride();
    }

    private void RefreshLedger()
    {
        var info = _realRecording.AutomaticAvailable ? _realRecording.Automatic.Ledger : null;
        LedgerPanel.Visibility = info is null ? Visibility.Collapsed : Visibility.Visible;
        if (info is null) return;
        var remaining = RecordingContract.LedgerLimit - info.Entries;
        var bytes = Math.Max(0, RecordingContract.LedgerByteLimit - info.Bytes);
        var low = remaining <= 1024 || info.Restored >= 3072 || bytes <= 1024 * 1024;
        LedgerSummary.SetResourceReference(TextBlock.ForegroundProperty, low ? "TeacherWarningBrush" : "TeacherMutedBrush");
        string hint = info.ArchiveFailed ? "自动归档未完成，请检查存储空间后重试" :
            info.SchoolDate is null ? "等待学校日期" :
            _realRecording.State.Active ? "录课保存后可归档" :
            info.Archivable > 0 ? $"可归档 {info.Archivable} 条，保留视频" : "暂无可归档记录";
        LedgerSummary.Text = $"记录余量 {remaining} 条 · 剩余 {bytes / 1024d / 1024:F2} MB · {hint}" +
            (info.Restored >= 3072 ? $" · 撤销记录剩余 {RecordingContract.LedgerLimit - info.Restored} 条" : "");
        ArchiveHistory.IsEnabled = !_automaticChanging && _realRecording.StateAvailable &&
            !_realRecording.State.Active && info is { SchoolDate: not null, Archivable: > 0 };
    }

    private async void ArchiveHistoryClicked(object sender, RoutedEventArgs e)
    {
        if (!ArchiveHistory.IsEnabled || _realRecording.Automatic.Ledger?.SchoolDate is not { } date) return;
        _automaticChanging = true;
        ArchiveFeedback.Text = "正在备份并归档往日记录…";
        RefreshAutomaticControls();
        try
        {
            ArchiveFeedback.Text = await _realRecording.SetAutomaticAsync(RecordingContract.ArchiveHistory, expectedDate: date);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ArchiveFeedback.Text = error.Message; }
        finally { _automaticChanging = false; RefreshAutomaticControls(); }
    }

    private sealed record SkipTarget(Guid Owner, UpcomingRecording Lesson, DateOnly? SchoolDate);
    private const string ChangedSkipNotice = "课表已变，未跳过。";
    private bool BrowsingOtherDate => _viewDate.HasValue && _viewDate != _today;

    private void RefreshTodayActions(int restorable)
    {
        var state = _realRecording.Automatic;
        var next = _realRecording.AutomaticAvailable ? HomeRecordingPresentation.ConfirmedNext(state) : null;
        bool browsing = BrowsingOtherDate;
        bool available = !_automaticChanging && !browsing && _realRecording.StateAvailable && _realRecording.AutomaticAvailable;
        bool scoped = RecordingContract.IsUpcomingTarget(next?.SkipTarget);
        bool currentDate = _clock.Read(Elapsed) is { CanStart: true, Now: { } now } && DateOnly.FromDateTime(now.Date) == _today;

        bool stale = next is not null && _today is { } date && DateOnly.FromDateTime(next.Start.Date) != date;
        if (stale) next = null;
        bool showToday = browsing && currentDate;
        NextPlanOverview.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        UpcomingSummary.BorderThickness = next is null ? new Thickness() : new Thickness(3, 0, 0, 0);
        UpcomingSummary.Padding = next is null ? new Thickness() : new Thickness(10, 0, 0, 0);
        PlanPending.Visibility = AutoRecordingNotice.Visibility != Visibility.Visible && next is null ? Visibility.Visible : Visibility.Collapsed;
        PlanPending.Text = stale ? "正在核对今天的录课安排…" :
            PlanPending.Visibility == Visibility.Visible ? HomeRecordingPresentation.Next(state, _realRecording.AutomaticAvailable) : "";
        ReturnToToday.Content = currentDate ? "回到今天" : "等待学校时间";
        ReturnToToday.Visibility = browsing ? Visibility.Visible : Visibility.Collapsed;
        ReturnToToday.IsEnabled = browsing && currentDate;
        TodaySkippedSummary.Visibility = browsing && currentDate && restorable > 0 ? Visibility.Visible : Visibility.Collapsed;
        TodaySkippedSummary.Text = $"今天有 {restorable} 节已跳过";
        NextPlanOverview.Text = next is null ? "" : (showToday
            ? $"今天 {next.Start:HH:mm}–{next.End:HH:mm} · {next.Subject}" : $"下一节 · {next.Subject}") +
            (!browsing && !scoped ? " · 旧服务不支持定点跳过" : "");
        NextPlanTime.Text = next is null ? "" : showToday
            ? $"{next.Start:yyyy-MM-dd} · ClassIsland 时间" : HomeRecordingPresentation.UpcomingTime(next);

        var target = available && scoped && next is not null
            ? new SkipTarget(state.ClientId, next, _today) : null;
        if (RealSkip.SetTarget(target) is SkipTarget pressed && available && pressed.Owner == state.ClientId &&
            (state.NextState == "None" || target is not null && pressed.Lesson != target.Lesson))
        {
            AutomaticFeedbackText.Text = ChangedSkipNotice;
            AutomaticFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "TeacherWarningBrush");
            AutomaticFeedbackText.Visibility = Visibility.Visible;
        }
        RealSkip.Visibility = !browsing && next is not null ? Visibility.Visible : Visibility.Collapsed;
        RealSkip.IsEnabled = target is not null;
        bool resume = SkippedToday;
        bool dayAvailable = available && !stale && (!resume || state is
            { Enabled: true, SuspendedByMode: false, NextState: "SkippedToday", SkipDate: not null });
        RealSkipDay.SetTarget(dayAvailable ? (state.ClientId, _today, resume, state.Resume?.Target,
            _realRecording.State.Control?.SessionId) : null);
        RealSkipDay.Visibility = browsing ? Visibility.Collapsed : Visibility.Visible;
        RealSkipDay.IsEnabled = dayAvailable;
        RealSkipDay.Content = resume ? "恢复今天的自动录课" : AutomaticRecordingReview.SkipDayLabel(_realRecording.State);
        RealSkipDay.ToolTip = resume ? "恢复今天余下的自动录课安排。" : "只跳过学校日期当天的自动录课。";
        AutomaticReview.Revalidate();
    }
    private sealed record SkippedRow(Guid Owner, RecordingExecution Entry, DateTimeOffset Start)
    {
        public string Label => $"已跳过 · {Start:HH:mm} · {Entry.Subject}";
        public string ActionName => $"恢复 {Start:HH:mm} 的{Entry.Subject}录课";
    }

    private SkippedRow[] RestorableLessons()
    {
        var state = _realRecording.Automatic;
        var clock = _clock.Read(Elapsed);
        if (!_realRecording.AutomaticAvailable || !_realRecording.StateAvailable || !state.Enabled ||
            state.SuspendedByMode || SkippedToday || !clock.CanStart || clock.Now is not { } now ||
            _today is not { } date || DateOnly.FromDateTime(now.Date) != date) return [];
        var source = _source?.Date == date ? _source : null;
        var effective = now.AddMilliseconds(clock.AgeMs);
        return (from entry in state.Recent.Concat(state.OlderSkips ?? [])
                where HasTeacherSkip(entry) && entry.Date == date && entry.SkipReceipt!.ProfileId == (source?.ProfileId ?? Guid.Empty)
                join plan in _plans on entry.Key equals plan.Key
                where plan.Selected && !plan.Conflict && plan.Start > effective && plan.Lesson.Subject == entry.Subject &&
                    (plan.Fixed || source is { Enabled: true, ClockVerified: true })
                orderby plan.Start
                select new SkippedRow(state.ClientId, entry, plan.Start)).ToArray();
    }

    private HashSet<string> _skippedKeys = [];
    private Dictionary<string, string> _fixedPhases = [];
    private bool RefreshSkippedLessons()
    {
        SkippedLessons.IsEnabled = !_automaticChanging;
        var rows = RestorableLessons();
        RefreshTodayActions(rows.Length);
        if (BrowsingOtherDate) rows = [];
        if (SkippedLessons.ItemsSource is not SkippedRow[] current || !current.SequenceEqual(rows))
            SkippedLessons.ItemsSource = rows;

        var state = _realRecording.Automatic;
        var keys = _realRecording.AutomaticAvailable && _viewDate == _today
            ? state.Recent.Concat(state.OlderSkips ?? []).Where(e => HasTeacherSkip(e) && e.Date == _today)
                .Select(e => e.Key).ToHashSet() : [];
        var phases = _realRecording.AutomaticAvailable && state.Ledger is { SchoolDate: { } date } info && date == _viewDate
            ? info.FixedPhases : [];
        if (_skippedKeys.SetEquals(keys) && _fixedPhases.Count == phases.Count &&
            phases.All(pair => _fixedPhases.GetValueOrDefault(pair.Key) == pair.Value)) return false;
        _fixedPhases = phases;
        _skippedKeys = keys;
        return true;
    }

    private async void RestoreLessonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsVisible: true, IsEnabled: true, DataContext: SkippedRow row }) return;
        if (BrowsingOtherDate || !RestorableLessons().Contains(row))
        {
            RefreshSkippedLessons();
            SetAutomaticFeedback("录课安排已变化，请重新核对。");
            return;
        }
        await AutomaticActionAsync(RecordingContract.RestoreSkippedLesson,
            expectedOccurrence: row.Entry.SkipReceipt!.Occurrence, reviewedSession: row.Entry.SessionId);
    }

    private static bool HasTeacherSkip(RecordingExecution entry) => entry is { Phase: "Skipped", SkipReceipt: { } receipt } &&
        RecordingContract.IsUpcomingTarget(receipt.Occurrence) && (entry.Fixed || receipt.ProfileId == entry.ProfileId);
    private static string PhaseLabel(RecordingExecution entry) => entry.Phase switch
    {
        "Starting" => "准备录制", "Recording" => "录制中", "Paused" => "已暂停", "Finalizing" => "正在保存",
        "Recorded" => "已保存", "Skipped" => HasTeacherSkip(entry) ? "老师跳过" : "未执行", "Missed" => "错过录制",
        "Conflict" => "计划冲突", "Interrupted" => "录课中断", "Unconfirmed" => "结果待核对", _ => "未完成"
    };
    private void SetAutomaticFeedback(string? message, bool pending = false, bool succeeded = false)
    {
        AutomaticFeedbackText.Text = message is null ? "" : (pending ? "本次操作：" : "上次操作：") + message;
        AutomaticFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, succeeded ? "TeacherSuccessBrush" :
            pending ? "TeacherMutedBrush" : "TeacherErrorBrush");
        AutomaticFeedbackText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }
    private async Task AutomaticActionAsync(string action, RecordingOptions? options = null, string? expectedOccurrence = null, Guid? reviewedSession = null, DateOnly? expectedDate = null)
    {
        if (_automaticChanging || !_realRecording.StateAvailable || !_realRecording.AutomaticAvailable) return;
        var upcoming = HomeRecordingPresentation.ConfirmedNext(_realRecording.Automatic);
        string? skippedSubject = action == RecordingContract.SkipPlannedUpcoming && upcoming?.SkipTarget == expectedOccurrence
            ? upcoming?.Subject : null;
        _automaticChanging = true; SetAutomaticFeedback("正在等待后台确认…", pending: true); RefreshAutomaticControls();
        try
        {
            await _realRecording.SetAutomaticAsync(action, options, expectedOccurrence, reviewedSession, expectedDate);
            SetAutomaticFeedback(action switch
            {
                RecordingContract.SkipPlannedUpcoming => string.IsNullOrWhiteSpace(skippedSubject) ? "已跳过" : $"已跳过 {skippedSubject}",
                RecordingContract.RestoreSkippedLesson => "已恢复这节课的自动录课",
                RecordingContract.ResumeSkippedDay => "已恢复今天的自动录课安排",
                _ => null
            }, succeeded: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { SetAutomaticFeedback(error.Message); }
        finally { _automaticChanging = false; RefreshAutomaticControls(); }
    }
    private Task ReviewAutomaticActionAsync(Button source, string action)
    {
        if (!source.IsEnabled || !source.IsVisible) return Task.CompletedTask;
        var date = _today;
        var client = _realRecording.Automatic.ClientId;
        SetAutomaticFeedback(null);
        return AutomaticRecordingReview.RequestAsync(AutomaticReview, source, AutomaticActions, action, _realRecording.State,
            () => source.IsEnabled && !_shutdown && client == _realRecording.Automatic.ClientId &&
                (action == "disable" ? _realRecording.Automatic.Enabled : !SkippedToday && date == _today),
            () => _realRecording.State, message => SetAutomaticFeedback(message),
            session => AutomaticActionAsync(action, reviewedSession: session, expectedDate: action == "skip-day" ? date : null));
    }

    private async void ToggleRealClicked(object sender, RoutedEventArgs e)
    {
        if (_realRecording.Automatic.Enabled) { await ReviewAutomaticActionAsync(ToggleReal, "disable"); return; }
        try
        {
            var options = RecordingWindow.ReadSavedOptions(_pipe);
            if (options is null) { SetAutomaticFeedback("请先到“录课控制 → 修改录制设置”配置屏幕、音源和目录，点击“保存录制设置”。"); return; }
            await AutomaticActionAsync("enable", options);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { SetAutomaticFeedback("录制设置无法读取：" + error.Message); }
    }
    private async void RealSkipClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || BrowsingOtherDate || !RealSkip.IsEnabled || !RealSkip.IsVisible) return;
        var state = _realRecording.Automatic;
        if (RealSkip.Target is SkipTarget target && target.Owner == state.ClientId && target.SchoolDate == _today &&
            target.Lesson == HomeRecordingPresentation.ConfirmedNext(state))
            await AutomaticActionAsync(RecordingContract.SkipPlannedUpcoming, expectedOccurrence: target.Lesson.SkipTarget);
    }
    private async void RealSkipDayClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || BrowsingOtherDate || !RealSkipDay.IsEnabled || !RealSkipDay.IsVisible) return;
        if (!SkippedToday) { await ReviewAutomaticActionAsync(RealSkipDay, "skip-day"); return; }
        if (_realRecording.Automatic.SkipDate is not { } date) return;
        var owner = _realRecording.Automatic.ClientId;
        SetAutomaticFeedback(null);
        if (_realRecording.Automatic.Resume is not { } preview)
        {
            SetAutomaticFeedback(_realRecording.Automatic.Error ?? "暂时无法核对今天的安排，请稍后重试或更新录课后台。");
            return;
        }
        AutomaticRecordingReview.ResumeDay(AutomaticReview, RealSkipDay, AutomaticActions, date, preview,
            () => !_shutdown && RealSkipDay.IsEnabled && _realRecording.Automatic.ClientId == owner &&
                _realRecording.Automatic.SkipDate == date && _realRecording.Automatic.Resume == preview,
            message => SetAutomaticFeedback(message),
            () => AutomaticActionAsync(RecordingContract.ResumeSkippedDay, expectedOccurrence: preview.Target, expectedDate: date));
    }
}
