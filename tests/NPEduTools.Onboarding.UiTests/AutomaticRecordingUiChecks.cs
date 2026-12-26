using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void RunAutomaticRecordingChecks()
    {
        RunCorruptRecordingPreviewChecks();
        string pipe = "NPEduTools.Test.automatic-ui." + Guid.NewGuid().ToString("N");
        string preferences = StartupPreferencesStore.PathFor(pipe);
        var clientType = typeof(AutoRecordingWindow).Assembly.GetType("NPEduTools.App.RecordingClient")!;
        var client = Activator.CreateInstance(clientType, [Application.Current.Dispatcher, pipe])!;
        // Cancel the nonexistent-pipe poll. Apply only synthetic responses, never a
        // real recorder, device probe, lease, or enable command.
        clientType.GetMethod("Detach")!.Invoke(client, null);
        var apply = clientType.GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var constructor = typeof(AutoRecordingWindow).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        AutoRecordingWindow? window = null;
        int settingsOpened = 0;
        try
        {
            window = (AutoRecordingWindow)constructor.Invoke([pipe, client, (Action)(() => settingsOpened++)]);
            Exercise(window, owner =>
            {
                string Text(string name) => ((TextBlock)owner.FindName(name)).Text;
                var idle = new AutomaticRecordingState(false, Guid.Empty, "自动录课未启用", null, []);
                void Show(AutomaticRecordingState state) => apply.Invoke(client,
                    [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null, "隔离回执", Automatic: state, Recording: new("Idle", "隔离空闲"))]);
                Assert(window.RealEventsEmpty.Text == "正在读取自动录课记录…", "initial history was reported as empty before the first reply");
                clientType.GetMethod("MarkUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, [null, null]);
                Assert(window.RealEventsEmpty.Text.Contains("暂时无法读取") && window.HistoryHint.Text.Contains("自动更新"),
                    "a failed first poll continued to show loading or empty history");
                Show(idle with { Error = "自动录课设置待检查" });
                Assert(window.RealEventsEmpty.Text.Contains("无法确认"), "ambiguous empty receipt was reported as confirmed empty");
                Show(idle);
                Assert(window.RealEventsEmpty.Text == "暂无自动录课记录", "a confirmed empty poll retained the unavailable state");
                Checks.Add("Initial read, failed first poll, ambiguous empty snapshot and confirmed empty history have distinct descriptions.");
                var preview = Text("PreviewStatus");
                Click(owner, "ToggleReal"); // No saved options: validation exits before any recording command.
                string validation = "请先到“录课控制 → 修改录制设置”配置屏幕、音源和目录";
                bool visibleValidation = Descendants<TextBlock>(owner).Any(block => block.Text.Contains(validation));
                Assert(visibleValidation, "missing recording settings were not explained");

                var record = new RecordingExecution("fixture", Guid.NewGuid(), new(2026, 10, 7), false,
                    new(2026, 10, 7, 10, 0, 0, TimeSpan.FromHours(8)),
                    new(2026, 10, 7, 10, 40, 0, TimeSpan.FromHours(8)),
                    "隔离测试课程", Guid.NewGuid(), "Recorded", "已保存", OutputFile: "fixture.mp4");
                var active = idle with { Enabled = true, Message = "正在自动录制：隔离测试课程", Recent = [record],
                    Next = new("隔离下一节", record.End.ToUniversalTime(), record.End.ToUniversalTime().AddMinutes(40),
                        SkipTarget: new string('a', 64)), NextState = "Ready" };
                Show(active);
                Assert(Text("RealStatus").Contains(active.Message), "a previous operation error masks the fresh recording status");
                Assert(Text("AutomaticFeedbackText").Contains(validation), "validation feedback vanished instead of remaining separate from live status");
                Assert(Text("PreviewStatus") == preview, "recording status changed the independent trial status");
                Assert(Button(owner, "ToggleReal").Content.ToString() == "关闭自动录课", "master toggle no longer follows the actual response");
                clientType.GetMethod("MarkUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, [null, null]);
                Assert(!Button(owner, "ToggleReal").IsEnabled && !Button(owner, "RealSkip").IsEnabled && !Button(owner, "RealSkipDay").IsEnabled,
                    "disconnected automatic page still permits changing today's schedule");
                Show(active);
                Assert(Button(owner, "ToggleReal").IsEnabled && Button(owner, "RealSkip").IsEnabled && Button(owner, "RealSkipDay").IsEnabled,
                    "fresh automatic snapshot did not restore controls");
                var review = (WorkspaceReview)owner.FindName("AutomaticReview");
                var control = new RecorderControl("Automatic", Guid.NewGuid(), "one", 0, 0);
                void Recording(RecorderControl target) => apply.Invoke(client,
                    [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null, "隔离回执",
                        Automatic: active, Recording: new("Paused", "已暂停", Control: target))]);
                Recording(control with { Owner = "Manual" });
                Assert(Equals(Button(owner, "RealSkipDay").Content, "跳过今天的自动录课"),
                    "manual recording suggested a confirmation for an immediate action");
                Assert(Text("StopTarget") == "手动录课已暂停" && !((TextBlock)owner.FindName("StopScope")).IsVisible,
                    "paused manual recording mislabeled in automatic settings");
                Recording(control);
                Assert(Equals(Button(owner, "RealSkipDay").Content, "跳过今天的自动录课…"),
                    "paused automatic recording did not signal a review");
                Assert(Text("StopTarget") == "自动录课已暂停" && ((TextBlock)owner.FindName("StopScope")).IsVisible,
                    "paused automatic recording missing target and scope");
                Click(owner, "StopCurrent");
                Assert(review.IsVisible && review.Detail.Text.Contains("后续自动录课安排不变"), "stop omitted scope");
                Recording(control with { SessionId = Guid.NewGuid() });
                Assert(!review.IsVisible && Text("AutomaticFeedbackText").Contains("未提交"), "stop review survived a session change");
                Recording(control);
                Click(owner, "RealSkipDay");
                Assert(review.IsVisible && review.Detail.Text.Contains("今天余下") && review.Notice.Text.Contains("立即停止") && Equals(review.AcceptButton.Content, "结束并跳过"),
                    "paused automatic recording skipped without a same-page review");
                review.CancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(!review.IsVisible && Button(owner, "RealSkipDay").IsVisible, "cancel did not restore plan actions");
                Click(owner, "ToggleReal");
                Assert(review.IsVisible && review.Detail.Text.Contains("重新开启"), "disable omitted the persistent effect");
                Snapshot(owner, "automatic-disable-review.png");
                Recording(control with { SessionId = Guid.NewGuid() });
                Assert(!review.IsVisible && Text("AutomaticFeedbackText").Contains("未提交"), "new session retained stale disable review");
                Click(owner, "RealSkipDay");
                clientType.GetMethod("MarkUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, [null, null]);
                Assert(!review.IsVisible && !Button(owner, "RealSkipDay").IsEnabled, "disconnect retained day-skip review");
                Checks.Add("Day skip and disable review a paused automatic session, cancel and invalidate on replacement or disconnect");
                Show(active with { Next = active.Next! with { SkipTarget = null } });
                Assert(Button(owner, "ToggleReal").IsEnabled && !Button(owner, "RealSkip").IsEnabled &&
                    Button(owner, "RealSkipDay").IsEnabled && Text("NextPlanOverview").Contains("旧服务不支持定点跳过"),
                    "a legacy snapshot without a skip target should disable only targeted skip and explain why");
                Checks.Add("Missing saved options fails before recording; a later actual recording response replaces live status while retaining separate operation feedback");

                Show(active with { Message = "录制后台连接中断；等待重新连接", Error = "当前运行状态未知" });
                Assert(Text("RealStatus").Contains("连接中断") && Text("RealStatus").Contains("未知"), "old operation feedback masks a disconnected status");
                Show(active with { Message = "自动录课已恢复，等待下一项", Error = null });
                Assert(Text("RealStatus").Contains("已恢复") && !Text("RealStatus").Contains("连接中断"), "recovery leaves a stale live message");
                var list = (ListBox)owner.FindName("RealEvents");
                Assert(list.Items.Count == 1 && list.Items[0].ToString()!.Contains("视频：fixture.mp4"), "actual execution records were lost");
                Assert(((TextBlock)owner.FindName("RealEventsEmpty")).Visibility == Visibility.Collapsed, "real records show an empty-state message");
                Checks.Add("Disconnect and recovery remain visible after an operation error; execution history still lists the saved-video path");

                var sameRows = list.ItemsSource;
                Show(active);
                Assert(ReferenceEquals(sameRows, list.ItemsSource), "identical polling snapshot rebuilt history and reset reading position");
                var recordFilter = (ComboBox)window.FindName("RecordFilter");
                recordFilter.SelectedIndex = 1;
                Assert(list.Items.Count == 0, "attention filter includes a successfully saved recording");
                recordFilter.SelectedIndex = 2;
                Assert(list.Items.Count == 1, "saved filter lost a recorded video");
                recordFilter.SelectedIndex = 0;
                Checks.Add("Actual record filters distinguish saved/attention states; unchanged polling keeps the history ItemsSource and reading position");
                var failed = record with
                {
                    Key = "failed-fixture", SessionId = Guid.NewGuid(), Phase = "Failed", Subject = "隔离实验课",
                    Reason = "保存过程被中断，保留已写入的片段。", OutputFile = @"C:\Isolated\incomplete.mp4",
                    RecoveryDirectory = @"C:\Isolated\recordings\recovery"
                };
                var sections = (TabControl)owner.FindName("AutoSections");
                sections.SelectedIndex = 4;
                var ledger = new RecordingLedgerStatus(record.Date, 4095, 16, 3100000, 3010, [], true);
                Show(active with { Recent = [record, failed], Ledger = ledger });
                window.UpdateLayout();
                Assert(Button(owner, "ArchiveHistory").IsEnabled && Text("LedgerSummary").Contains("余量 1 条") &&
                    Text("LedgerSummary").Contains("3010 条"), "capacity or archive action is missing");
                Snapshot(owner, "recording-ledger-capacity.png");
                Show(active with { Ledger = ledger with { SchoolDate = null } });
                Assert(!Button(owner, "ArchiveHistory").IsEnabled, "archive with an unverified date");
                Checks.Add("Recording history exposes remaining capacity and date-bound archive next to recent recordings");
                Show(active with { Recent = [record, failed] });
                var search = (TextBox)owner.FindName("RecordSearch");
                search.Text = " FIXTURE.MP4 ";
                Assert(list.Items.Count == 1 && list.Items[0].ToString()!.Contains("fixture.mp4"), "file search ignored case or whitespace");
                recordFilter.SelectedIndex = 1;
                Assert(list.Items.Count == 0 && Text("RealEventsEmpty").Contains("没有匹配"), "query bypassed the attention filter");
                search.Text = "隔离实验课";
                var searchRows = list.ItemsSource;
                Show(active with { Recent = [record, failed] });
                Assert(list.Items.Count == 1 && ReferenceEquals(list.ItemsSource, searchRows), "poll reset the searched list");
                search.Text = "保存过程";
                Assert(list.Items.Count == 1, "reason search lost an interrupted lesson");
                search.Text = failed.Date.ToString("yyyy-MM-dd");
                Assert(list.Items.Count == 1, "date search lost a matching lesson");
                Click(owner, "ClearRecordSearch");
                Assert(search.Text.Length == 0 && recordFilter.SelectedIndex == 1, "clear search lost the status filter");
                Checks.Add("History search matches subject, date, reason and file with status filtering and stable polling");
                owner.UpdateLayout();
                Assert(list.Items.Count == 1 && list.Items[0].ToString()!.Contains("保留片段") &&
                    Descendants<Button>(list).Any(action => action.IsVisible && Equals(action.Content, "打开保留片段")) &&
                    !Descendants<Button>(list).Any(action => action.IsVisible && Equals(action.Content, "打开原视频")),
                    "unsuccessful history row did not show a recovery location and the matching action");
                recordFilter.SelectedIndex = 0;
                Snapshot(owner, "teacher-recording-history.png");
                sections.SelectedIndex = 0;
                Show(active);
                Checks.Add("Actual history shows a failed row's reason and recovery action separately from a saved video");
                Show(idle);
                File.WriteAllText(preferences.Replace(".startup.json", ".recording.json", StringComparison.Ordinal), "{");
                Click(owner, "ToggleReal");
                Assert(Text("AutomaticFeedbackText").Contains("录制设置无法读取"), "invalid saved settings lack separate feedback");
                Assert(File.ReadAllText(preferences.Replace(".startup.json", ".recording.json", StringComparison.Ordinal)) == "{", "rendering or validation rewrote unreadable saved options");
                Show(active);
                Assert(Text("RealStatus").Contains(active.Message), "unreadable settings mask the actual recording state");
                Snapshot(owner, "automatic-status-recovered.png");
                Checks.Add("Unreadable saved options: preserve the file, show operation feedback, and continue displaying fresh actual status");

                Show(active with { Message = "课堂模式暂停自动录课", SuspendedByMode = true });
                Assert(Button(owner, "ToggleReal").ToolTip.ToString()!.Contains("暂停仍然有效"), "mode suspension warning changed");
                Assert(!Button(owner, "RealSkip").IsVisible, "a suspended recording schedule still offered skip");
                Click(owner, "AutoRecordingSettings", true);
                Assert(settingsOpened == 1, "settings action no longer uses the existing entry point");
                Show(idle);
                Assert(((TextBlock)owner.FindName("RealEventsEmpty")).Visibility == Visibility.Visible, "empty execution history lacks its explanation");
                owner.Width = 1040; owner.Height = 700;
                Snapshot(owner, "automatic-status-minimum.png");
                Assert(((TextBlock)owner.FindName("AutomaticFeedbackText")).ActualHeight > 0, "minimum window loses operation feedback");
                Assert(Button(owner, "AutoHide", true).ActualHeight > 0, "minimum window loses footer controls");
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = typeof(AutoRecordingWindow);
                var clock = (SchoolClockTracker)type.GetField("_clock", flags)!.GetValue(owner)!;
                var schoolDate = new DateOnly(2026, 10, 12);
                var now = new DateTimeOffset(2026, 10, 12, 14, 0, 0, TimeSpan.Zero);
                var at = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                Guid connection = Guid.NewGuid(), bridge = Guid.NewGuid();
                for (int i = 0; i < 3; i++)
                    clock.Accept(new(connection, bridge, i + 1, 0, now.AddSeconds(i * .5), 0, "Advancing", "fixture", null),
                        at - TimeSpan.FromSeconds(1 - i * .5), 0);
                clock.ConfirmDate();
                var book = RecordingPlanBook.Create() with { Recurring = [], Dated =
                    [new(Guid.NewGuid(), "数学", schoolDate, new(14, 30), new(15, 15)),
                     new(Guid.NewGuid(), "数学", schoolDate, new(15, 30), new(16, 15)),
                     new(Guid.NewGuid(), "明天的阅读", schoolDate.AddDays(1), new(9, 0), new(9, 40))] };
                type.GetField("_book", flags)!.SetValue(owner, book);
                type.GetField("_today", flags)!.SetValue(owner, schoolDate);
                type.GetField("_viewDate", flags)!.SetValue(owner, schoolDate);
                type.GetMethod("RebuildPlans", flags)!.Invoke(owner, null);
                type.GetMethod("Render", flags, [typeof(bool)])!.Invoke(owner, [true]);
                ((TabControl)owner.FindName("AutoSections")).SelectedIndex = 0;
                var first = CalendarRecordingPlanner.Build(book, schoolDate, null)[0];
                var skipped = new RecordingExecution(first.Key, Guid.Empty, schoolDate, true, first.Start, first.End,
                    "数学", Guid.NewGuid(), "Skipped", "老师跳过", SkipReceipt: new(new string('A', 64), Guid.Empty));
                var later = active with { ClientId = Guid.NewGuid(), Recent = [], OlderSkips = [skipped],
                    Message = "自动录课已开启", Next = new("数学", first.Start.AddHours(1), first.End.AddHours(1), SkipTarget: new string('B', 64)) };
                type.GetMethod("SetAutomaticFeedback", flags)!.Invoke(owner, [null, false, false]);
                Show(later);
                owner.UpdateLayout();
                owner.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
                var rows = (ItemsControl)owner.FindName("SkippedLessons");
                Assert(rows.Items.Count == 1 && Descendants<Button>(rows).Single(b => Equals(b.Content, "恢复这节")).IsEnabled,
                    "future skipped lesson unavailable after the brief receipt");
                var stable = rows.ItemsSource;
                Show(later);
                Assert(ReferenceEquals(stable, rows.ItemsSource), "identical polls rebuilt the restore button");
                Snapshot(owner, "automatic-restore-lesson.png");
                var datePicker = (DatePicker)owner.FindName("PlanDate");
                var name = (TextBox)owner.FindName("DatedName");
                var start = (TextBox)owner.FindName("DatedStart");
                var end = (TextBox)owner.FindName("DatedEnd");
                var editor = (Border)owner.FindName("DatedEditor");
                var grid = (DataGrid)owner.FindName("Plans");
                var back = Button(owner, "ReturnToToday");
                var summary = (TextBlock)owner.FindName("TodaySkippedSummary");
                Guid? Editing() => (Guid?)type.GetField("_editingDated", flags)!.GetValue(owner);
                Click(owner, "NewDated");
                name.Text = "今天的草稿";
                Click(owner, "TomorrowButton");
                grid.SelectedIndex = 0;
                Assert(Editing() == book.Dated[2].Id, "tomorrow did not select the saved slot");
                name.Text = "明天的草稿"; start.Text = "09:10"; end.Text = "09:45";
                window.ShowWorkspaceSection(false, false);
                owner.UpdateLayout();
                Assert(datePicker.SelectedDate == schoolDate.AddDays(1).ToDateTime(TimeOnly.MinValue) &&
                    rows.Items.Count == 0 && back.IsVisible && back.IsEnabled && !Button(owner, "RealSkip").IsVisible &&
                    !Button(owner, "RealSkipDay").IsVisible && summary.IsVisible && summary.Text.Contains("1 节") &&
                    Text("NextPlanOverview").Contains("今天 15:30"), "reopening tomorrow lost the school-day context");
                Snapshot(owner, "automatic-return-to-today.png");
                Click(owner, "ReturnToToday");
                owner.UpdateLayout();
                Assert(name.Text == "今天的草稿" && Editing() is null && editor.IsVisible && grid.SelectedItem is null &&
                    !back.IsVisible && !summary.IsVisible && rows.Items.Count == 1 && Button(owner, "RealSkip").IsVisible,
                    "returning today leaked tomorrow's draft or lost the restorable lesson");
                Click(owner, "TomorrowButton");
                Assert(Editing() == book.Dated[2].Id && name.Text == "明天的草稿" &&
                    start.Text == "09:10" && end.Text == "09:45" && editor.IsVisible && grid.SelectedIndex == 0,
                    "tomorrow lost the unsaved changes or the existing slot identity");
                Show(later with { Next = null, NextState = "SkippedToday", SkipDate = schoolDate, Resume = new(new string('C', 64), later.Next) });
                Assert(back.IsVisible && !Button(owner, "RealSkipDay").IsVisible && !summary.IsVisible,
                    "a skipped day leaked its resume option into tomorrow");
                Show(later with { Next = null, NextState = "None" });
                Assert(back.IsVisible && summary.IsVisible && !Button(owner, "RealSkip").IsVisible,
                    "today became unreachable after skipping its last lesson");
                Click(owner, "TodayButton");
                Checks.Add("Browsing another date hides today's skips, shows recovery count and preserves drafts including the original slot ID");
                Show(later with { Next = null, NextState = "SkippedToday", SkipDate = schoolDate,
                    Resume = new(new string('D', 64), later.Next) });
                Assert(rows.Items.Count == 0, "day skip exposed individual restores");
                Click(owner, "RealSkipDay");
                Assert(review.IsVisible && review.Detail.Text.Contains("15:30"), "day review missing first affected lesson");
                Show(later with { Next = null, NextState = "SkippedToday", SkipDate = schoolDate,
                    Resume = new(new string('E', 64), later.Next) });
                Assert(!review.IsVisible, "old review applied to a new skip on the same date");
                Checks.Add("Automatic plan preserves a future teacher skip beyond recent history and expires stale day reviews");
                Show(later);
                owner.UpdateLayout();
                var skip = Button(owner, "RealSkip");
                int clicks = 0;
                skip.Click += (_, _) => clicks++;
                var finger = new FixtureTouch(218, owner, new Point(10, 10));
                void Touch(RoutedEvent routed) => skip.RaiseEvent(new System.Windows.Input.TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = routed });
                try
                {
                    Touch(UIElement.PreviewTouchDownEvent);
                    Assert(skip.IsPressed, "fixture could not press the plan action");
                    finger.MoveTo(new Point(-12, 8));
                    Touch(UIElement.PreviewTouchMoveEvent);
                    finger.MoveTo(new Point(8, 8));
                    Touch(UIElement.PreviewTouchUpEvent);
                    Assert(clicks == 0, "sliding back in revived a cancelled touch");
                    Touch(UIElement.PreviewTouchDownEvent);
                    Show(later with { ClientId = Guid.NewGuid() });
                    Show(later);
                    Touch(UIElement.PreviewTouchUpEvent);
                    Assert(clicks == 0 && !skip.IsPressed, "a different management owner inherited a touch");
                    Touch(UIElement.PreviewTouchDownEvent);
                    Show(later);
                    Touch(UIElement.PreviewTouchUpEvent);
                    Assert(clicks == 1 && !skip.IsPressed, "a stable touch did not invoke exactly once");
                }
                finally { finger.Stop(); }
                skip.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
                    Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent });
                Assert(skip.IsPressed, $"fixture could not press with the mouse (enabled={skip.IsEnabled}, visible={skip.IsVisible}, captured={skip.IsMouseCaptured})");
                ((TabControl)owner.FindName("AutoSections")).SelectedIndex = 1;
                Assert(!skip.IsPressed && !skip.IsMouseCaptured && clicks == 1, "leaving the tab kept a mouse press");
                ((TabControl)owner.FindName("AutoSections")).SelectedIndex = 0;
                Checks.Add("Touch slide-out, owner replacement, stable tap, and mouse capture cancellation on tab change");

                var midnight = now.Date.AddDays(1);
                var midnightUtc = new DateTimeOffset(midnight, TimeSpan.Zero);
                var midnightAt = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                for (int i = 0; i <= 3; i++)
                {
                    var frame = new SchoolClockFrame(connection, bridge, 4 + i, 0, midnightUtc.AddSeconds((i - 3) * .5), 0, "Advancing", "fixture", null);
                    clock.Accept(frame, midnightAt - TimeSpan.FromSeconds((3 - i) * .5), 0);
                    type.GetMethod("ObserveCalendar", flags)!.Invoke(owner, [frame]);
                }
                type.GetMethod("Render", flags, [typeof(bool)])!.Invoke(owner, [true]);
                Assert(datePicker.SelectedDate == midnight && !skip.IsVisible && !skip.IsEnabled &&
                    rows.Items.Count == 0 && name.Text == "明天的草稿", "school midnight kept yesterday's skip or lost the new day's draft");
                Checks.Add("School midnight drops the old target before the next host poll and restores the new day's draft");
                Checks.Add("Trial stays independent; preserve mode-pause warning, settings action, empty history, and minimum layout");
                window.Shutdown();
            });
        }
        finally
        {
            window?.Shutdown();
            clientType.GetMethod("Detach")!.Invoke(client, null);
            foreach (string suffix in new[] { ".recording-preview.json", ".recording-plans.json", ".recording.json" })
            {
                string path = preferences.Replace(".startup.json", suffix, StringComparison.Ordinal);
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
    private static void RunCorruptRecordingPreviewChecks()
    {
        string pipe = "NPEduTools.Test.corrupt-preview-ui." + Guid.NewGuid().ToString("N");
        string preferences = StartupPreferencesStore.PathFor(pipe);
        string path = preferences.Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal);
        var clientType = typeof(AutoRecordingWindow).Assembly.GetType("NPEduTools.App.RecordingClient")!;
        var client = Activator.CreateInstance(clientType, [Application.Current.Dispatcher, pipe])!;
        clientType.GetMethod("Detach")!.Invoke(client, null);
        var constructor = typeof(AutoRecordingWindow).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var original = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new PreviewState(2, new(), [new(null, "应开始", "语文", null!)], []));
        AutoRecordingWindow? window = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, original);
            window = (AutoRecordingWindow)constructor.Invoke([pipe, client, (Action)(() => { })]);
            Assert(((TextBlock)window.FindName("ErrorText")).Text.Contains("原文件已保留"), "corrupt trial history is not explained");
            Assert(!Button(window, "TogglePreview").IsEnabled, "corrupt history still permits trial writes");
            clientType.GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client,
                [new HostResponse(1, Guid.NewGuid(), "Succeeded", null, "isolated active recording",
                    Recording: new("Recording", "隔离后台仍在录制", Control: new("Automatic", Guid.NewGuid(), "fixture", 0, 0)),
                    Automatic: new(true, Guid.NewGuid(), "隔离自动录课仍在运行", null, []))]);
            Assert(Button(window, "StopCurrent").IsEnabled && ((TextBlock)window.FindName("LatestRecording")).Text.Contains("仍在录制"),
                "corrupt rehearsal history interfered with actual recording controls/status");
            Assert(File.ReadAllBytes(path).SequenceEqual(original), "opening the recording page changed corrupt history");
            Checks.Add("Malformed local trial history: null event text cannot crash page construction; preserve bytes, disable trial writes, retain fresh actual recording status and stop control; no recorder/sensors");
        }
        finally
        {
            window?.Shutdown(); clientType.GetMethod("Detach")!.Invoke(client, null);
            foreach (string suffix in new[] { ".recording-preview.json", ".recording-plans.json", ".recording-preview.json.pre-plan-book.bak" })
            {
                string item = preferences.Replace(".startup.json", suffix, StringComparison.Ordinal);
                if (File.Exists(item)) File.Delete(item);
            }
        }
    }
}
