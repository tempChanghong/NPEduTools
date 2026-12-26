using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunRecordingHistoryDiagnosticsChecks()
    {
        RunRecordingHistoryReadingChecks();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.recording-history." + Guid.NewGuid().ToString("N");
        string preferences = StartupPreferencesStore.PathFor(pipe);
        var main = (MainWindow)typeof(MainWindow).GetConstructors(flags).Single().Invoke([pipe, null, false]);
        main.ShowActivated = false;
        main.ShowInTaskbar = false;
        main.SourceInitialized += (_, _) =>
        {
            const int extendedStyle = -20;
            const int noActivate = 0x08000000;
            nint handle = new WindowInteropHelper(main).Handle;
            SetRecordingFixtureWindowStyle(handle, extendedStyle, QuickWindowStyle(handle, extendedStyle) | noActivate);
        };
        typeof(MainWindow).GetMethod("InitializeRecording", flags)!.Invoke(main, null);
        var client = typeof(MainWindow).GetField("_recording", flags)!.GetValue(main)!;
        var clientType = client.GetType();
        var apply = clientType.GetMethod("Apply", flags)!;
        var at = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
        var profile = Guid.NewGuid();
        // These locations stand in for data already checked by the Host. The fixture
        // tests how the view represents that evidence and never opens any location.
        string video = Path.Combine(_output, "recovered-fixture.mp4");
        string fragments = Path.Combine(_output, "interrupted-fixture");
        string pendingFragments = Path.Combine(_output, "unconfirmed-fixture");
        RecordingExecution Entry(string subject, string phase, string reason, int halfHour) => new(
            Guid.NewGuid().ToString("N"), profile, DateOnly.FromDateTime(at.Date), false,
            at.AddMinutes(halfHour * 30), at.AddMinutes(halfHour * 30 + 20), subject, Guid.NewGuid(), phase, reason);
        var saved = Entry("语文", "Recorded", "后台重启后确认上次成品已保存并校验。", 5) with { OutputFile = video };
        var interrupted = Entry("地理", "Interrupted", "上次录课尚未确认完成；发现保留片段。", 4) with
            { RecoveryDirectory = fragments, HasRecoverableParts = true };
        var unknown = Entry("信息技术", "Unconfirmed", "上次录课结果未确认。", 3);
        var unknownWithParts = Entry("历史", "Unconfirmed", "已发现原会话保留片段。", 2) with
            { RecoveryDirectory = pendingFragments, HasRecoverableParts = true };
        var failedWithParts = Entry("化学", "Failed", "录像设备停止响应，已发现保留片段。", 2) with
            { RecoveryDirectory = fragments, HasRecoverableParts = true };
        var skipped = Entry("数学", "Skipped", "老师已定点跳过这节。", 2) with { SkipReceipt = new(new string('A', 64), profile) };
        var occupied = Entry("物理", "Skipped", "上一会话仍然占用，本次没有开始。", 1);
        var missed = Entry("英语", "Missed", "有效录制时段已结束。", 0);
        RecordingExecution[] history = [saved, interrupted, unknown, unknownWithParts, failedWithParts, skipped, occupied, missed];

        void ApplyHistory(RecordingExecution[] recent, RecordingState? current = null)
        {
            var status = new AutomaticRecordingState(false, Guid.Empty, "自动录课未开启", null, recent, NextState: "Disabled");
            apply.Invoke(client, [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null,
                "isolated recording history", Recording: current ?? new("Idle", "准备录制"), Automatic: status)]);
            main.UpdateLayout();
        }

        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        try
        {
            main.Show();
            main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            ApplyHistory([saved, unknown]);
            clientType.GetMethod("MarkUnavailable", flags)!.Invoke(client, [null, null]);
            Click(main, "RecordingNav");
            Click(main, "RecordingRecordsTab");
            main.UpdateLayout();
            var plan = (AutoRecordingWindow)typeof(MainWindow).GetField("_autoRecordingWindow", flags)!.GetValue(main)!;
            var list = (ListBox)plan.FindName("RealEvents");
            var filter = (ComboBox)plan.FindName("RecordFilter");
            var empty = (TextBlock)plan.FindName("RealEventsEmpty");
            Assert(((FrameworkElement)main.FindName("RecordingPlanHost")).IsVisible && list.IsVisible && !plan.IsVisible,
                "the real recording history did not open in MainWindow");
            var requested = new Size(840, 600);
            SizeFixtureWindow(main, requested);
            var actual = new Size(Math.Round(main.ActualWidth), Math.Round(main.ActualHeight));
            string capture = $"recording-history-{actual.Width:0}x{actual.Height:0}";
            if (actual != requested) capture += "-fallback-for-840x600";
            Checks.Add($"Recording history viewport: requested 840×600 DIP; actual {actual.Width:0}×{actual.Height:0} DIP.");
            Assert(plan.HistoryWaiting.IsVisible && plan.HistoryCount.Text == "上次读取 2 条 · 1 条需要处理" &&
                list.Items.Count == 2 && !empty.IsVisible, "a workspace opened after disconnect missed the cached history");
            Snapshot(main, "history-open-after-disconnect.png");
            Checks.Add("Opening the records tab after a disconnect immediately identifies the previous snapshot, including attention count.");

            ListBoxItem Row(int index)
            {
                list.ScrollIntoView(list.Items[index]);
                main.UpdateLayout();
                PumpUntil(() => list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem item &&
                    FlowElements<TextBlock>(item).Any(block => block.IsVisible), "the history row template was not realized");
                return (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
            }

            void AssertRow(int index, RecordingExecution entry, string outcome, string? location = null,
                string[]? actions = null)
            {
                var row = Row(index);
                var text = FlowElements<TextBlock>(row).Where(block => block.IsVisible).Select(block => block.Text).ToArray();
                string time = entry.Start.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                Assert(text.Any(value => value.Contains(time, StringComparison.Ordinal) && value.Contains(entry.Subject, StringComparison.Ordinal) &&
                        !value.Contains(outcome, StringComparison.Ordinal)) &&
                    text.Contains(outcome, StringComparer.Ordinal) && text.Contains(entry.Reason, StringComparer.Ordinal),
                    $"{entry.Subject}: date/subject, outcome and reason must be readable in separate elements: {string.Join(" | ", text)}");
                Assert(!text.Contains("已跳过") && !text.Contains("已错过") && !text.Contains("中断待检查"),
                    $"{entry.Subject}: an obsolete outcome label is still present");
                if (location is not null)
                    Assert(text.Any(value => value.Contains(location, StringComparison.Ordinal)),
                        $"{entry.Subject}: evidence location was not displayed");
                else
                    Assert(!text.Any(value => value.Contains(video, StringComparison.Ordinal) ||
                        value.Contains(fragments, StringComparison.Ordinal) || value.Contains(pendingFragments, StringComparison.Ordinal)),
                        $"{entry.Subject}: another row's location was retained");
                var buttons = FlowElements<Button>(row).Where(button => button.IsVisible).ToArray();
                Assert(buttons.All(button => button.IsEnabled) &&
                    buttons.Select(button => button.Content?.ToString()).SequenceEqual(actions ?? []),
                    $"{entry.Subject}: unexpected actions {string.Join(", ", buttons.Select(button => button.Content))}");
            }

            CheckHistorySearchAndOpen(main, plan, Row, ApplyHistory);
            CheckRecordingRecheck(main, plan, pipe, (RecordingClient)client, unknown, saved, Row);
            ApplyHistory(history, new("Unconfirmed", "录制连接中断，结果尚未核对。", OutputFile: video));
            Assert(list.Items.Count == history.Length && !empty.IsVisible, "confirmed history is incomplete");
            Assert(!((TextBlock)plan.FindName("RecheckFeedback")).IsVisible,
                "a saved confirmation contradicted a newer pending snapshot of the same session");
            Assert(((TextBlock)plan.FindName("LatestRecording")).Text.Contains("结果待核对") &&
                !((Button)plan.FindName("OpenLatestVideo")).IsEnabled && !((Button)plan.FindName("OpenLatestFolder")).IsEnabled,
                "unconfirmed live result advertised a saved video or recovery folder");
            AssertRow(0, saved, "已保存", video, ["打开原视频", "导出分享副本", "打开原视频文件夹"]);
            AssertRow(1, interrupted, "录课中断", fragments, ["检查保留片段", "检查保存位置", "仅恢复可用片段"]);
            AssertRow(2, unknown, "结果待核对", actions: ["检查保存位置"]);
            AssertRow(3, unknownWithParts, "结果待核对", pendingFragments, ["检查保留片段", "检查保存位置", "仅恢复可用片段"]);
            AssertRow(4, failedWithParts, "未完成", fragments, ["打开保留片段", "仅恢复可用片段"]);
            Assert(FlowElements<Button>(Row(2)).Any(button => button.IsVisible && button.Content?.ToString() == "检查保存位置"),
                "an unconfirmed row without a recovery directory did not offer 检查保存位置");
            Assert(!FlowElements<Button>(Row(0)).Any(button => button.IsVisible && Equals(button.Content, "检查保存位置")),
                "a recorded row still offered 检查保存位置");
            AssertRow(5, skipped, "老师跳过");
            AssertRow(6, occupied, "未执行");
            AssertRow(7, missed, "错过录制");
            Row(0);
            Snapshot(main, capture + "-all.png");
            Reachable(main, filter);
            var center = filter.TranslatePoint(new Point(filter.ActualWidth / 2, filter.ActualHeight / 2), main);
            Assert(main.InputHitTest(center) is DependencyObject hit && (ReferenceEquals(hit, filter) || filter.IsAncestorOf(hit)),
                "the recording history filter is clipped or cannot be reached at the compact viewport");

            Assert(((TextBlock)plan.FindName("HistoryCount")).Text == "共 8 条 · 6 条需要处理", "incorrect attention count");
            var search = (TextBox)plan.FindName("RecordSearch");
            var searchCenter = search.TranslatePoint(new Point(search.ActualWidth / 2, search.ActualHeight / 2), main);
            Assert(main.InputHitTest(searchCenter) is DependencyObject textHit &&
                (ReferenceEquals(textHit, search) || search.IsAncestorOf(textHit)), "history search is not reachable");
            search.Text = "地理";
            main.UpdateLayout();
            Assert(list.Items.Count == 1 && !empty.IsVisible && ((TextBlock)plan.FindName("HistoryCount")).Text == "共 1 条 · 1 条需要处理",
                "search should count only the matching attention rows");
            CheckClassroomHits(main, plan.ClearRecordSearch);
            Assert(search.Padding.Right >= plan.ClearRecordSearch.ActualWidth, "clear action overlaps search input");
            Snapshot(main, "recording-history-search.png");
            Click(plan, "ClearRecordSearch");
            main.UpdateLayout();
            Assert(list.Items.Count == history.Length && search.Text.Length == 0, "clearing history search lost rows");
            var reset = (Button)plan.FindName("ClearRecordFilters");
            const string manualName = "手动录课示例.mp4";
            var manualVideo = new RecordingState("Saved", "手动录课已保存", OutputFile: Path.Combine(fragments, manualName));
            void ManualOnly()
            {
                apply.Invoke(client, [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null,
                    "manual result only", Recording: manualVideo)]);
                main.UpdateLayout();
            }
            var exporter = plan.ShareExporter;
            var recover = plan.RecoverParts;
            int mediaRequests = 0;
            plan.ShareExporter = (_, _, _) => { mediaRequests++; throw new InvalidOperationException("unexpected export"); };
            plan.RecoverParts = (_, _) => { mediaRequests++; throw new InvalidOperationException("unexpected recovery"); };
            filter.SelectedIndex = 2;
            search.Text = "语文";
            list.SelectedIndex = 0;
            var selected = list.SelectedItem;
            var source = list.ItemsSource;
            clientType.GetMethod("MarkUnavailable", flags)!.Invoke(client, [null, null]);
            main.UpdateLayout();
            Assert(plan.HistoryWaiting.IsVisible && plan.HistoryCount.Text == "上次读取 8 条 · 匹配 1 条" &&
                !empty.IsVisible && ReferenceEquals(selected, list.SelectedItem) &&
                FlowElements<Button>(Row(0)).Any(button => button.IsVisible && button.IsEnabled && Equals(button.Content, "打开原视频")),
                "disconnect lost the saved file or made a filtered cache look current");
            Snapshot(main, "history-cached.png");
            ApplyHistory(history.ToArray());
            Assert(!plan.HistoryWaiting.IsVisible && plan.HistoryCount.Text == "共 1 条" &&
                ReferenceEquals(source, list.ItemsSource) && ReferenceEquals(selected, list.SelectedItem) &&
                search.Text == "语文" && filter.SelectedIndex == 2, "identical reconnect rebound rows or kept a stale label");
            apply.Invoke(client, [new HostResponse(Protocol.Version, Guid.NewGuid(), "Rejected", "Unavailable", "未连接")]);
            main.UpdateLayout();
            Assert(plan.HistoryWaiting.IsVisible && ReferenceEquals(source, list.ItemsSource),
                "missing both states did not identify the previous snapshot");
            ApplyHistory(history);
            ManualOnly();
            Assert(plan.HistoryWaiting.IsVisible && plan.LatestRecordingTitle.Text == manualName &&
                ReferenceEquals(source, list.ItemsSource), "manual-only response confirmed or cleared automatic history");
            search.Text = "音乐";
            main.UpdateLayout();
            Assert(empty.Text.Contains("上次读取") && plan.HistoryWaiting.IsVisible && reset.IsVisible &&
                plan.HistoryCount.Text == "上次读取 8 条 · 匹配 0 条", "filtered cache lost its source or reset action");
            Reachable(main, reset);
            Snapshot(main, "history-cached-no-match.png");
            var filtered = list.ItemsSource;
            ApplyHistory(history, manualVideo);
            Assert(!plan.HistoryWaiting.IsVisible && empty.Text == "最近的记录中没有匹配项" &&
                ReferenceEquals(filtered, list.ItemsSource) && search.Text == "音乐" && filter.SelectedIndex == 2,
                "reconnecting a filtered list did not update the empty explanation in place");
            Click(plan, "ClearRecordFilters");
            ApplyHistory([], manualVideo);
            ManualOnly();
            Assert(empty.Text.Contains("暂时无法读取") && plan.HistoryHint.IsVisible && !reset.IsVisible &&
                plan.LatestRecordingTitle.Text == manualName, "missing automatic receipt was reported as confirmed empty");
            Snapshot(main, "history-unavailable.png");
            plan.ShareExporter = exporter;
            plan.RecoverParts = recover;
            Assert(mediaRequests == 0, "availability changes replayed a media operation");
            Checks.Add("Automatic history ages independently of manual results. Offline files, filters, selection and list identity survive identical reconnects without replay.");
            ApplyHistory([], manualVideo);
            Assert(empty.Text == "暂无自动录课记录" && !plan.HistoryHint.IsVisible && !reset.IsVisible && ((TextBlock)plan.FindName("HistoryCount")).Text == "",
                "no automatic history looked like a failed search");
            Snapshot(main, "history-confirmed-empty.png");
            ApplyHistory(history, manualVideo);
            filter.SelectedIndex = 1;
            search.Text = manualName;
            main.UpdateLayout();
            Assert(empty.Text == "最近的记录中没有匹配项" && reset.IsVisible && list.Items.Count == 0 &&
                ((TextBlock)plan.FindName("LatestRecordingTitle")).Text == manualName, "manual result disappeared or was searched as automatic");
            Reachable(main, reset);
            Snapshot(main, "history-no-automatic-match.png");
            Click(plan, "ClearRecordFilters");
            Assert(filter.SelectedIndex == 0 && search.Text == "" && list.Items.Count == history.Length && !reset.IsVisible,
                "clear filters did not reset both criteria");
            ApplyHistory(history);
            Checks.Add("Manual video stays visible across empty and filtered automatic history. A single action resets both criteria.");
            CheckShareExportReceipt(video);
            CheckShareExportControls(main, plan, Row, state => ApplyHistory(history, state),
                () => clientType.GetMethod("MarkUnavailable", flags)!.Invoke(client, [null, null]), video, capture,
                path => ApplyHistory([Entry("数学", "Recorded", "视频已保存", 6) with { OutputFile = path }, saved]));
            CheckShareExportWorkerProtocol(main, plan, () => Row(0), source => ApplyHistory([saved with { OutputFile = source }]));
            ApplyHistory(history);

            filter.SelectedIndex = 1;
            main.UpdateLayout();
            Assert(list.Items.Count == 6, "attention filter lost the unconfirmed rows");
            AssertRow(2, unknownWithParts, "结果待核对", pendingFragments, ["检查保留片段", "检查保存位置", "仅恢复可用片段"]);
            var parseReceipt = typeof(AutoRecordingWindow).GetMethod("ReadRecoveryReceipt", BindingFlags.Static | BindingFlags.NonPublic)!;
            string ValidReceipt(string outputFile) => JsonSerializer.Serialize(new
            { outputFile, isPartial = true, skippedParts = new[] { "part-0002.mkv" } }, RecordingContract.Json);
            string partialVideo = Path.Combine(pendingFragments, "部分恢复-fixture.mp4");
            var receipt = parseReceipt.Invoke(null, [pendingFragments, ValidReceipt(partialVideo)]);
            Assert(receipt is not null && (string?)receipt.GetType().GetProperty("OutputFile")?.GetValue(receipt) == partialVideo,
                "valid partial receipt did not expose the separate output path");
            try
            {
                parseReceipt.Invoke(null, [pendingFragments, ValidReceipt(video)]);
                Assert(false, "a receipt from another folder could replace this session's recovery result");
            }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { }
            try
            {
                string duplicate = JsonSerializer.Serialize(new { outputFile = partialVideo, isPartial = true,
                    skippedParts = new[] { "part-0002.mkv", "part-0002.mkv" } }, RecordingContract.Json);
                parseReceipt.Invoke(null, [pendingFragments, duplicate]);
                Assert(false, "duplicate skipped files inflated a partial receipt");
            }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { }
            Checks.Add("Recording history shows unconfirmed results without claiming a saved video, offers partial recovery only for verified fragment directories, and rejects a receipt from another directory.");

            Assert(filter.Items.Count == 4 && filter.Items[3] is ComboBoxItem { Content: "老师跳过" },
                "the fourth history filter is not the explicit teacher-skip filter");
            filter.SelectedIndex = 3;
            main.UpdateLayout();
            Assert(list.Items.Count == 1 && !empty.IsVisible, "receipt filter admitted a generic skipped or non-skip row");
            AssertRow(0, skipped, "老师跳过");
            Snapshot(main, capture + "-teacher-skip.png");
            ApplyHistory([occupied, missed]);
            Assert(filter.SelectedIndex == 3 && list.Items.Count == 0 && empty.IsVisible,
                "the active filter retained a stale receipt after a fresh snapshot");
            filter.SelectedIndex = 0;
            main.UpdateLayout();
            Assert(list.Items.Count == 2 && !empty.IsVisible, "returning to all records did not show the fresh snapshot");
            AssertRow(0, occupied, "未执行");
            AssertRow(1, missed, "错过录制");
            Checks.Add("Real WPF history distinguishes teacher receipts, non-execution, interruption, missed lessons and verified saved video; row actions follow location evidence, 检查保存位置 is offered for every unconfirmed/interrupted row even without a recovery directory and not for recorded rows, and the teacher-skip filter survives refresh.");

            ApplyHistory(history);
            filter.SelectedIndex = 1;
            var review = (WorkspaceReview)plan.FindName("RecoveryReview");
            var cancel = (Button)review.FindName("CancelButton");
            var confirm = (Button)review.FindName("AcceptButton");
            int starts = 0;
            plan.RecoverParts = (directory, token) =>
            {
                starts++;
                Assert(directory == fragments && !token.IsCancellationRequested, "wrong fragment recovery request");
                return Task.FromResult(new AutoRecordingWindow.PartialRecoveryReceipt(
                    Path.Combine(directory, "部分恢复-fixture.mp4"), true, Enumerable.Range(1, 45).Select(i => $"part-{i:0000}.mkv").ToArray()));
            };
            void Press(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                main.UpdateLayout();
            }
            void ReviewGeography()
            {
                Press(FlowElements<Button>(Row(0)).Single(b => b.IsVisible && Equals(b.Content, "仅恢复可用片段")));
                Assert(review.IsVisible && !list.IsVisible && Window.GetWindow(review) == main &&
                    new WindowInteropHelper(plan).Handle == 0 && ((TextBlock)review.FindName("Target")).Text.Contains("地理") &&
                    ((TextBlock)review.FindName("Detail")).Text.Contains(fragments), "wrong inline recovery target");
            }
            ReviewGeography();
            Assert(System.Windows.Input.FocusManager.GetFocusedElement(main) == cancel, "recovery did not focus Cancel");
            Reachable(main, cancel);
            Reachable(main, confirm);
            CheckButtonCenters(main, cancel, confirm);
            Snapshot(main, "recording-recovery-840-600.png");
            Press(cancel);
            Assert(list.IsVisible && filter.SelectedIndex == 1 && starts == 0, "cancel lost history context or started recovery");
            ReviewGeography();
            ApplyHistory(history.Where(item => item.SessionId != interrupted.SessionId).ToArray());
            Press(confirm);
            Assert(!review.IsVisible && starts == 0, "another lesson with the same location inherited recovery");
            ApplyHistory(history);
            ReviewGeography();
            ApplyHistory(history, new("Recording", "正在录制"));
            Assert(!review.IsVisible && starts == 0, "recording did not invalidate recovery");
            ApplyHistory(history);
            ReviewGeography();
            Click(main, "RecordingPlanTab");
            Click(main, "RecordingRecordsTab");
            main.UpdateLayout();
            Assert(list.IsVisible && !review.IsVisible && starts == 0, "review survived tab switch");
            ReviewGeography();
            Press(confirm);
            Press(confirm);
            Assert(starts == 1 && !review.IsVisible && ((Button)plan.FindName("OpenRecoveredVideo")).IsVisible,
                "confirmed recovery did not yield exactly one result");
            var recovered = (TextBlock)plan.FindName("RecoveryFeedback");
            Assert(recovered.Text.Contains("地理 · 2026-12-04 10:00") && recovered.Text.Contains("已部分恢复") &&
                !((Button)plan.FindName("LocatePreviousShare")).IsVisible && ((Button)plan.FindName("LocateShare")).IsVisible &&
                ((TextBlock)plan.FindName("ShareExportFeedback")).Text.Contains("语文"),
                "partial recovery displaced a different lesson's recheck or share result");
            Snapshot(main, capture + "-partial-recovery.png");
            var launch = plan.OpenRecordingPath;
            plan.OpenRecordingPath = _ => throw new IOException();
            Press(plan.OpenRecoveredVideo);
            Assert(plan.RecoveryOpenError.Text.Contains("地理") && plan.RecoveryOpenError.Text.Contains("恢复视频") && recovered.Text.Contains("已部分恢复") &&
                plan.ShareOpenError.Text.Contains("分享副本"), "recovery open failure overwrote another receipt");
            Snapshot(main, "recovered-video-open-failed.png");
            plan.OpenRecordingPath = _ => { };
            Press(plan.OpenRecoveredVideo);
            Assert(!plan.RecoveryOpenError.IsVisible && plan.ShareOpenError.Text.Contains("分享副本"),
                "recovery retry cleared the wrong error");
            plan.OpenRecordingPath = launch;
            Checks.Add("A recovered video failure and retry leave the recovery result and previous share error intact.");
            Checks.Add("Inline recovery preserves the filter, invalidates on changed sessions, recording or navigation and submits once.");

            var share = plan.OpenShareCopy.ToolTip;
            var details = plan.RecoveryDetails;
            var toggle = plan.ToggleRecoveryDetails;
            var folder = plan.OpenRecoveryParts;
            var names = Enumerable.Range(1, 45).Select(i => $"part-{i:0000}.mkv").ToArray();
            string? copied = null;
            plan.CopyRecoveryText = text => copied = text;
            void Start(Func<CancellationToken, Task<AutoRecordingWindow.PartialRecoveryReceipt>> recover)
            {
                plan.RecoverParts = (_, token) => recover(token);
                ReviewGeography();
                Press(confirm);
            }
            void Fail(IOException error)
            {
                Start(_ => Task.FromException<AutoRecordingWindow.PartialRecoveryReceipt>(error));
                PumpUntil(() => !plan.CancelRecovery.IsVisible && !review.IsVisible, "failure did not finish");
                main.UpdateLayout();
                Assert(!plan.OpenRecoveredVideo.IsVisible && !details.IsVisible && recovered.Text.StartsWith("地理 · 2026-12-04 10:00"),
                    "failure inherited a video, expanded details or another lesson");
            }
            Assert(recovered.Text.Contains("跳过 45 段") && !recovered.Text.Contains("mkv") && !folder.IsVisible,
                "partial result lost its count or listed files in the summary");
            Press(toggle);
            Assert(details.IsVisible && details.IsReadOnly && details.Text.Contains(names[23]) && !details.Text.Contains(names[24]) &&
                details.Text.Contains("21 段已省略"), "partial list did not omit whole items");
            Press(plan.CopyRecoveryDetails);
            Assert(copied == recovered.Text + Environment.NewLine + details.Text, "copy lost the lesson or truncation note");
            details.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main)!, Environment.TickCount, Key.Escape)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Assert(!details.IsVisible && Equals(toggle.Content, "查看详情"), "Escape did not close recovery details");
            Checks.Add("Partial recovery offers a keyboard-accessible, selectable preview with 24 whole names, a precise omission count and a copy action.");

            string JsonFailure(string code, int total = 0, string[]? parts = null) => JsonSerializer.Serialize(
                new RecordingRecoveryFailure(1, code, total, parts ?? []), RecordingContract.Json);
            string unavailable = JsonFailure("NoUsableParts", 45, names.Take(24).ToArray());
            ApplyHistory([saved, interrupted with { RecoveryDirectory = Path.Combine(fragments, "missing") }]);
            Fail(AutoRecordingWindow.ReadRecoveryFailure(unavailable, ""));
            PumpUntil(() => typeof(AutoRecordingWindow).GetField("_recovery", flags)!.GetValue(plan) is null,
                "missing folder check did not finish");
            Assert(!folder.IsVisible && toggle.IsVisible, "offered a missing retained folder");
            Directory.CreateDirectory(fragments);
            ApplyHistory(history, new("Failed", "最近一次失败", RecoveryDirectory: pendingFragments));
            Fail(AutoRecordingWindow.ReadRecoveryFailure(unavailable, "old message"));
            PumpUntil(() => folder.IsVisible, "no folder action for verified source");
            main.UpdateLayout();
            Assert(recovered.Text.Contains("45 个片段") && !recovered.Text.Contains("mkv") && toggle.IsVisible,
                "recovery failure summary was not bounded");
            Reachable(main, folder);
            Reachable(main, toggle);
            Snapshot(main, capture + "-unusable.png");
            search.Text = "化学";
            main.UpdateLayout();
            Assert(plan.LocateRecovery.IsVisible && list.Items.Count == 1, "filtered recovery lost the original locator");
            Press(toggle);
            Reachable(main, details);
            Reachable(main, plan.CopyRecoveryDetails);
            Assert(details.Text.Contains("不可恢复 45 段") && details.Text.Contains("21 段已省略") && !details.Text.Contains(names[24]),
                "incorrect failure preview");
            Assert(plan.RecoveryResult.ActualHeight == plan.HistoryMessages.MaxHeight &&
                plan.RecoveryDetails.ActualHeight >= 80, "expanded recovery did not fit the feedback viewport");
            Snapshot(main, capture + "-details.png");
            var opened = new List<string>();
            plan.OpenRecordingPath = _ => throw new UnauthorizedAccessException();
            Press(folder);
            PumpUntil(() => plan.RecoveryOpenError.Text.Contains("保留片段"), "recovery folder failure not shown");
            plan.OpenRecordingPath = opened.Add;
            Press(folder);
            PumpUntil(() => opened.Count == 1, "folder action did not open the original source");
            Assert(opened[0] == fragments && plan.RecoveryOpenError.Text == "", "filter redirected the folder or kept a stale error");
            ApplyHistory(history.Where(entry => entry.SessionId != interrupted.SessionId).ToArray());
            Assert(!folder.IsVisible, "a different lesson with the same folder inherited the action");
            ApplyHistory(history);
            Press(plan.LocateRecovery);
            Assert(search.Text == "" && list.SelectedItem?.ToString()?.Contains("地理") == true, "locator jumped to the wrong lesson");
            filter.SelectedIndex = 1;
            Checks.Add("Changing search or dropping the original session never retargets the retained folder or locator.");

            string legacy = "恢复失败，原始片段已保留：清单中的片段均不可恢复：" + string.Join("、", names);
            Fail(new IOException(legacy[..300]));
            PumpUntil(() => folder.IsVisible, "legacy recovery did not finish");
            Press(toggle);
            Assert(details.Text.Contains("详情不全") && details.Text.Contains("总数未知") && !recovered.Text.Contains("45") &&
                details.Text.Split(Environment.NewLine).Skip(1).All(names.Contains), "legacy text invented a count or showed a partial name");
            Snapshot(main, capture + "-legacy.png");
            Fail(AutoRecordingWindow.ReadRecoveryFailure(JsonFailure("NoUsableParts", 45, ["part-000"]), "读取清单失败"));
            Assert(!folder.IsVisible && !recovered.Text.Contains("45"), "invalid worker list was trusted");
            Fail(AutoRecordingWindow.ReadRecoveryFailure("not-json", ""));
            Assert(!toggle.IsVisible && recovered.Text.Contains("保存位置"), "empty stderr duplicated the summary as details");
            Fail(AutoRecordingWindow.ReadRecoveryFailure(JsonFailure("LowSpace"), ""));
            Assert(recovered.Text.Contains("释放空间") && !toggle.IsVisible, "low space guidance was lost");
            Fail(AutoRecordingWindow.ReadRecoveryFailure(JsonFailure("MissingTools"), ""));
            Assert(recovered.Text.Contains("FFmpeg"), "component guidance was lost");
            Fail(new IOException("录制组件正忙，请等当前录制或恢复结束后重试。"));
            Assert(recovered.Text.Contains("正忙"), "busy guidance was lost");
            Start(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("cancel fixture completed unexpectedly");
            });
            Assert(plan.CancelRecovery.IsVisible, "cancel was unavailable");
            Press(plan.CancelRecovery);
            PumpUntil(() => recovered.Text.Contains("恢复已取消"), "cancellation looked like failure");
            Assert(!toggle.IsVisible && !folder.IsVisible && !plan.OpenRecoveredVideo.IsVisible && share is not null &&
                Equals(share, plan.OpenShareCopy.ToolTip) && plan.OpenShareCopy.IsVisible, "cancellation inherited actions or lost the previous share");
            Checks.Add("Legacy truncation has no invented total. Invalid receipts, busy, missing components, storage and cancellation keep distinct outcomes and preserve the previous share.");
            SizeFixtureWindow(main, new Size(1120, 760));
            Fail(AutoRecordingWindow.ReadRecoveryFailure(unavailable, ""));
            PumpUntil(() => folder.IsVisible, "wide recovery did not finish");
            Press(toggle);
            Reachable(main, plan.CopyRecoveryDetails);
            Snapshot(main, "recovery-details-wide.png");
            Start(_ => Task.FromResult(new AutoRecordingWindow.PartialRecoveryReceipt(Path.Combine(fragments, "恢复.mp4"), false, [])));
            Assert(recovered.Text.Contains("全部片段") && plan.OpenRecoveredVideo.IsVisible && !toggle.IsVisible &&
                !details.IsVisible && !folder.IsVisible && Equals(share, plan.OpenShareCopy.ToolTip), "new full result kept previous failure actions");
            Checks.Add("A complete recovery clears expanded failure details and stale folder actions without replacing the last share.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            main.Close();
            foreach (string suffix in new[] { ".recording.json", ".recording-preview.json", ".recording-plans.json" })
                File.Delete(preferences.Replace(".startup.json", suffix, StringComparison.Ordinal));
        }
    }
}
