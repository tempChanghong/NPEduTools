using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckQuickClassroomActions()
    {
        string pipe = "NPEduTools.Test.quick-classroom." + Guid.NewGuid().ToString("N");
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        var main = PrivateWorkspace(pipe);
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => { }, () => { });
        typeof(MainWindow).GetField("_quick", WorkspaceFlags)!.SetValue(main, quick);
        var start = new DateTimeOffset(2026, 10, 12, 14, 30, 0, TimeSpan.Zero);
        var lesson = new UpcomingRecording("数学", start, start.AddMinutes(45), SkipTarget: new string('a', 64));
        var schedule = new AutomaticRecordingState(true, Guid.NewGuid(), "自动录课已开启", null, [], Next: lesson, NextState: "Ready");
        var another = schedule with { Next = lesson with { Start = start.AddHours(1), End = start.AddMinutes(105), SkipTarget = new string('b', 64) } };
        var recording = new RecordingState("Recording", "录制中", Seconds: 76, Control: new("Automatic", Guid.NewGuid(), "auto", 0, 0));
        var session = new ManualStudyState(Guid.NewGuid(), 1, Guid.NewGuid(), "Active", null, start, start.AddHours(1), true, 600);
        var hidden = new StudyHostState(new string('c', 64), "APPLIED", "INTEGRATED", "ACTIVE", "Active", "WINDOW_ACTIVE", true,
            start, new(start, start.AddHours(1)), null, null, Display: new(Guid.NewGuid(), true, false, 600));
        var school = new HostResponse(1, Guid.NewGuid(), "Succeeded", null, "学校自习", Study: hidden);
        var outside = school with { Study = hidden with { Phase = "Outside" } };
        var manual = school with { ManualStudy = session, Study = hidden with { Manual = session } };
        var scheduled = MainWindow.QuickStudyTarget(school, manual)!;
        var local = MainWindow.QuickStudyTarget(outside, manual)!;
        var date = DateOnly.FromDateTime(start.Date);
        var entry = new RecordingExecution("first", Guid.Empty, date, true, start, lesson.End, lesson.Subject, Guid.NewGuid(),
            "Skipped", "老师跳过", SkipReceipt: new(lesson.SkipTarget!, Guid.Empty));
        var currentPlan = another with { Recent = [entry] };
        var currentSchool = school;
        var sent = new ConcurrentQueue<HostRequest>();
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            if (request.Automatic?.Action is RecordingContract.SkipPlannedUpcoming or RecordingContract.RestoreSkippedLesson
                or RecordingContract.ResumeSkippedDay || request.StudyHide is not null) sent.Enqueue(request);
            if (request.Automatic?.Action is RecordingContract.RestoreSkippedLesson or RecordingContract.ResumeSkippedDay)
                Volatile.Write(ref currentPlan, schedule);
            var result = request.Capability switch
            {
                "study.status" => Volatile.Read(ref currentSchool),
                "manual.study.status" => manual,
                _ => new HostResponse(1, request.RequestId, "Succeeded", null, "完成", Recording: recording, Automatic: Volatile.Read(ref currentPlan))
            };
            return Task.FromResult(result with { RequestId = request.RequestId });
        }, stop.Token));
        var skip = (Button)quick.FindName("AutomaticSkipNext");
        var back = (Button)quick.FindName("StudyReturn");
        void Press(Button button) => Assert((bool)typeof(QuickAccessWindow).GetMethod("BeginRecordingPress", WorkspaceFlags)!
            .Invoke(quick, [button, null, Key.Space])!, "quick action could not start");
        void Release(Button button) => typeof(QuickAccessWindow).GetMethod("ReleaseRecordingPress", WorkspaceFlags)!.Invoke(quick, [button, true]);
        void ShowReturn(QuickStudyReturn target) => quick.UpdateStudyReturn(target, Stopwatch.GetTimestamp());
        try
        {
            Assert(scheduled.ManualSession is null && local.ManualSession == session.SessionId &&
                MainWindow.QuickStudyTarget(school with { Study = hidden with { ProjectionPriority = true } }, manual) is null &&
                MainWindow.QuickStudyTarget(school with { Study = hidden with { Display = hidden.Display! with { HiddenRemainingSeconds = 0 } } }, manual) is null &&
                MainWindow.QuickStudyTarget(outside, manual with { ManualStudy = session with { SessionId = Guid.NewGuid() } }) is null,
                "study return crossed ownership, projection or hidden expiry");
            quick.ReturnStudy = main.ReturnQuickStudyAsync;
            quick.SkipUpcoming = _ => throw new InvalidOperationException("stale gesture");
            quick.Update(new TouchAssistState(true, false, false, "已开启"), "PPT 辅助已开启", true, "就绪", true);
            quick.UpdateClassroomMode(new("日常模式", "自动录课按原有启用状态与计划判断。", "日常", false));
            quick.UpdateStudy("学校自习时段", "自习进行中", "", "查看学校自习", true);
            quick.UpdateRecording(recording);
            quick.UpdateAutomaticRecording(schedule, true);
            Assert(Equals(quick.AutomaticSkipDay.Content, "跳过今天的自动录课…"), "sidebar missed day-skip review");
            var preparing = MainWindow.QuickStudyTarget(school with { Study = hidden with {
                Phase = "Preparing", SchoolNow = start.AddMinutes(-2),
                Display = hidden.Display! with { HiddenRemainingSeconds = 120 } } }, manual)!;
            ShowReturn(preparing);
            Assert(!preparing.Display.UntilScheduledStart && ((TextBlock)quick.FindName("StudyStatus")).Text == "开始时自动返回",
                "scheduled preview should explain automatic return without sending a hide flag on show");
            ShowReturn(scheduled);
            quick.OpenPanel(); quick.UpdateLayout();
            Reachable(quick, back); Reachable(quick, skip);
            Assert(((TextBlock)quick.FindName("StudyStatus")).Text == "自习展示已收起", "missing hidden status");
            Snapshot(quick, "quick-classroom-actions.png", (Grid)quick.FindName("SidebarFrame"));
            var frame = (Grid)quick.FindName("SidebarFrame");
            quick.SetDensity(.8); quick.OpenPanel(); quick.UpdateLayout();
            var side = (ColumnDefinition)quick.FindName("LeftColumn");
            var originalWidth = frame.Width;
            var originalColumn = side.Width;
            side.Width = new GridLength(side.Width.Value - (frame.Width - 235) / .8);
            frame.Width = 235;
            quick.UpdateAutomaticRecording(schedule with { Next = lesson with { Subject = "数学 · 函数与导数专题复习" } }, true);
            quick.UpdateLayout();
            var pause = (Button)quick.FindName("RecordingPause");
            var stopButton = (Button)quick.FindName("RecordingStop");
            stopButton.BringIntoView(); quick.UpdateLayout();
            Snapshot(quick, "quick-classroom-narrow-controls.png", frame);
            Assert(RelativeBounds(pause, quick).Bottom <= RelativeBounds(stopButton, quick).Top &&
                stopButton.ActualWidth > 100 && DockPanel.GetDock((Button)quick.FindName("StudyButton")) == Dock.Bottom,
                "narrow recording stop or study link ran out of space");
            CheckClassroomHits(quick, pause);
            CheckClassroomHits(quick, stopButton);
            CheckClassroomTarget(quick, quick.PauseButton);
            CheckClassroomTarget(quick, quick.PowerButton);
            var stopPosition = RelativeBounds(stopButton, quick);
            Click(quick, "RecordingStop"); quick.UpdateLayout();
            var cancel = (Button)quick.FindName("RecordingCancelStop");
            Snapshot(quick, "quick-classroom-confirm.png", frame);
            var cancelPosition = RelativeBounds(cancel, quick);
            // WPF can accumulate subpixel transform errors when the scroll offset changes.
            Assert(cancel.IsVisible && (cancelPosition.TopLeft - stopPosition.TopLeft).Length < .001 &&
                (cancelPosition.BottomRight - stopPosition.BottomRight).Length < .001,
                $"cancel moved away from the stop tap: {stopPosition} -> {RelativeBounds(cancel, quick)}");
            CheckClassroomHits(quick, cancel, stopPosition);
            Click(quick, "RecordingCancelStop"); quick.UpdateLayout();
            skip.BringIntoView(); quick.UpdateLayout();
            var title = (TextBlock)quick.FindName("UpcomingSubject");
            Snapshot(quick, "quick-classroom-narrow.png", frame);
            Assert(RelativeBounds(title, quick).Bottom <= RelativeBounds(skip, quick).Top &&
                RelativeBounds(skip, quick).Height >= 43.5 && RelativeBounds(back, quick).Height >= 43.5,
                $"narrow panel title {RelativeBounds(title, quick)} skip {RelativeBounds(skip, quick)} return {RelativeBounds(back, quick)}");
            frame.Width = originalWidth;
            side.Width = originalColumn;
            quick.SetDensity(1); quick.OpenPanel();
            ((ScrollViewer)quick.FindName("ToolsPage")).ScrollToTop();
            quick.UpdateAutomaticRecording(schedule, true); quick.UpdateLayout();
            Press(skip); quick.UpdateAutomaticRecording(another, true); Release(skip);
            Assert(!((TextBlock)quick.FindName("UpcomingFeedback")).IsVisible, "held press skipped replacement lesson");
            quick.UpdateAutomaticRecording(schedule with { Next = lesson with { SkipTarget = null } }, true);
            Assert(!skip.IsVisible, "legacy host exposed an unscoped skip");
            quick.UpdateAutomaticRecording(schedule, false);
            Assert(!skip.IsVisible, "unconfirmed host exposed skip");
            quick.UpdateAutomaticRecording(schedule, true);
            ShowReturn(scheduled); Press(back); ShowReturn(local); Release(back);
            Assert(back.IsEnabled && sent.IsEmpty, "held press returned to another session");
            quick.UpdateStudyReturn(scheduled, Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency);
            Assert(!back.IsVisible && ((TextBlock)quick.FindName("StudyStatus")).Text == "自习进行中",
                "expired snapshot offered return or retained hidden status");
            ShowReturn(local); Click(quick, "StudyReturn");
            PumpUntil(() => back.IsEnabled, "takeover check did not settle");
            Assert(sent.IsEmpty, "manual return bypassed school takeover");
            foreach (var target in new[] { local, scheduled })
            {
                Volatile.Write(ref currentSchool, target == local ? outside : school);
                quick.OpenPanel(); ShowReturn(target); quick.UpdateLayout();
                Click(quick, "StudyReturn"); Click(quick, "StudyReturn");
                PumpUntil(() => !back.IsVisible, "study return did not close the panel");
                Assert(sent.TryDequeue(out var show) && show.StudyHide == target.Display &&
                    show.Capability == (target == local ? "manual.study.show" : "study.show") && sent.IsEmpty &&
                    Protocol.Validate(show) is null && !main.IsVisible, "wrong study return, repeated request or main window opened");
            }
            Checks.Add("Quick study return: hidden only, fresh, scoped, projection/takeover/expiry guarded, one named-pipe request per manual or school return");
            WorkspaceCall(main, "InitializeRecording");
            WorkspaceCall(main, "ConfigureQuickRecording");
            quick.UpdateStudy("当前没有自习任务", "可开始手动自习", "", "开始自习", false);
            PumpUntil(() => WorkspaceField<RecordingClient>(main, "_recording").StateAvailable, "recording state was not received");
            quick.OpenPanel(); quick.UpdateLayout();
            PumpUntil(() => skip.IsEnabled && skip.IsVisible, "recording poll did not expose next lesson");
            quick.UpdateAutomaticRecording(schedule, true);
            Press(skip); Release(skip); Click(quick, "AutomaticSkipNext");
            PumpUntil(() => ((TextBlock)quick.FindName("UpcomingFeedback")).Text.Contains("已跳过"), "no skip receipt");
            Click(quick, "AutomaticSkipNext");
            Assert(!((Button)quick.FindName("AutomaticSkipDay")).IsEnabled, "day skip not guarded while next lesson changes");
            Assert(sent.TryDequeue(out var command) && command.Automatic?.ExpectedOccurrence == lesson.SkipTarget &&
                Protocol.Validate(command) is null && sent.IsEmpty && !skip.IsEnabled && !main.IsVisible, "skip not pinned or repeated onto the next lesson");
            var undo = (Button)quick.FindName("UndoUpcoming");
            quick.UpdateLayout(); undo.BringIntoView(); quick.UpdateLayout();
            Assert(undo.IsVisible && undo.IsEnabled, "missing undo for acknowledged skip");
            Snapshot(quick, "quick-classroom-skipped.png", (Grid)quick.FindName("SidebarFrame"));
            Press(undo); Release(undo); Click(quick, "UndoUpcoming");
            PumpUntil(() => ((TextBlock)quick.FindName("UpcomingFeedback")).Text.Contains("已恢复"), "no undo receipt");
            Assert(sent.TryDequeue(out var restore) && restore.Automatic?.SessionId == entry.SessionId &&
                restore.Automatic.ExpectedOccurrence == lesson.SkipTarget && Protocol.Validate(restore) is null &&
                !undo.IsVisible && sent.IsEmpty && !main.IsVisible, "undo restored a different math class or sent twice");
            var day = schedule with { SkipDate = date, Next = null, NextState = "SkippedToday",
                Resume = new(new string('C', 64), lesson) };
            Volatile.Write(ref currentPlan, day);
            quick.UpdateAutomaticRecording(day, true);
            ((Expander)quick.FindName("AutomaticRecordingDetails")).IsExpanded = true;
            quick.UpdateLayout();
            var review = (WorkspaceReview)quick.FindName("AutomaticReview");
            Click(quick, "AutomaticResumeDay");
            Assert(review.IsVisible && review.Notice.Text.Contains("立即") && review.Target.Text.Contains("10月12日") &&
                review.Detail.Text.Contains("单独跳过") && review.Detail.Text.Contains("14:30") && sent.IsEmpty, "resume missing school date, scope or warning");
            quick.UpdateAutomaticRecording(day with { SkipDate = date.AddDays(1) }, true);
            Assert(!review.IsVisible && sent.IsEmpty, "resume confirmation survived a date change");
            quick.UpdateAutomaticRecording(day, true);
            Click(quick, "AutomaticResumeDay"); quick.UpdateLayout();
            Snapshot(quick, "quick-resume-day.png", (Grid)quick.FindName("SidebarFrame"));
            review.AcceptButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            PumpUntil(() => !((Button)quick.FindName("AutomaticResumeDay")).IsVisible, "day was not resumed");
            Assert(sent.TryDequeue(out var resumed) && resumed.Automatic?.ExpectedDate == date &&
                resumed.Automatic.ExpectedOccurrence == day.Resume.Target && resumed.Automatic.Action == RecordingContract.ResumeSkippedDay && Protocol.Validate(resumed) is null && sent.IsEmpty,
                "day resume not scoped to school date");
            Checks.Add("Undo targets the original math lesson. Day resume rechecks the school date before sending.");
            PumpUntil(() => skip.IsEnabled, "skip remained disabled after receipt");
            Checks.Add("Quick recording: stale and legacy targets rejected, exact upcoming occurrence over named pipe, double tap blocked after fast reply");
        }
        finally
        {
            main.Close(); quick.Shutdown(); stop.Cancel();
            SynchronizationContext.SetSynchronizationContext(previous);
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
