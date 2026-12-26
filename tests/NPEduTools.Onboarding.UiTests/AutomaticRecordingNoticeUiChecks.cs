using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetRecordingFixtureWindowStyle(nint window, int index, int style);

    private static void RunAutomaticRecordingNoticeChecks()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.automatic-recording-notice." + Guid.NewGuid().ToString("N");
        var main = (MainWindow)typeof(MainWindow).GetConstructors(fields).Single().Invoke([pipe, null, false]);
        main.ShowActivated = false;
        main.ShowInTaskbar = false;
        main.SourceInitialized += (_, _) =>
        {
            const int extendedStyle = -20;
            const int noActivate = 0x08000000;
            nint handle = new WindowInteropHelper(main).Handle;
            SetRecordingFixtureWindowStyle(handle, extendedStyle, QuickWindowStyle(handle, extendedStyle) | noActivate);
        };
        Func<Task<RecordingEnvironment>> probe = () => Task.FromResult(
            new RecordingEnvironment(true, null, [new("fixture", "隔离大屏", 0, 0, 1920, 1080, true)], [], []));
        typeof(MainWindow).GetField("_recordingProbe", fields)!.SetValue(main, probe);
        typeof(MainWindow).GetMethod("InitializeRecording", fields)!.Invoke(main, null);
        var client = typeof(MainWindow).GetField("_recording", fields)!.GetValue(main)!;
        var clientType = client.GetType();
        clientType.GetMethod("Detach")!.Invoke(client, null);
        var apply = clientType.GetMethod("Apply", fields)!;
        var markUnavailable = clientType.GetMethod("MarkUnavailable", fields)!;
        var clientId = (Guid)clientType.GetField("_client", fields)!.GetValue(client)!;
        var idle = new RecordingState("Idle", "准备录制");
        var initial = new AutomaticRecordingState(false, Guid.Empty, "自动录课未开启", null, [], NextState: "Disabled");
        var now = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
        var date = DateOnly.FromDateTime(now.Date);
        const string className = "隔离地理";
        var next = new UpcomingRecording(className, now.AddMinutes(5), now.AddMinutes(50), SkipTarget: new string('A', 64));
        var ready = initial with { Enabled = true, ClientId = clientId, Message = "自动录课已开启", Next = next, NextState = "Ready" };
        var recovering = ready with { Message = "后台短暂停顿，正在重新校时。", NextState = "Recovering" };
        const string reviewReason = "学校时钟回跳，当前课程不能安全续录。";
        var review = ready with { Enabled = false, Message = reviewReason, NextState = "ReviewRequired" };
        string preferences = StartupPreferencesStore.PathFor(pipe);

        void Apply(AutomaticRecordingState automatic, RecordingState? recording = null)
        {
            apply.Invoke(client, [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null,
                "isolated recording status", Recording: recording ?? idle, Automatic: automatic)]);
            main.UpdateLayout();
        }

        T Element<T>(Window window, string name) where T : FrameworkElement =>
            window.FindName(name) as T ?? throw new InvalidOperationException("Recording fixture control missing: " + name);
        var homeNext = Element<TextBlock>(main, "HomeRecordingNext");
        var homeAction = Button(main, "HomeRecordingNoticeAction");
        var homeScroll = Element<ScrollViewer>(main, "HomePage");

        try
        {
            main.Show();
            main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            Click(main, "RecordingNav");
            var plan = (AutoRecordingWindow)typeof(MainWindow).GetField("_autoRecordingWindow", fields)!.GetValue(main)!;
            // The notice fixture owns its status snapshots. Give the day-skip control
            // the same isolated school date without connecting to a real ClassIsland.
            typeof(AutoRecordingWindow).GetField("_today", fields)!.SetValue(plan, date);
            var planNext = Element<TextBlock>(plan, "NextPlanOverview");
            var toggle = Button(plan, "ToggleReal");
            var targetSkip = Button(plan, "RealSkip");
            var daySkip = Button(plan, "RealSkipDay");
            var dayScroll = Element<ScrollViewer>(plan, "DayScroll");

            void AssertNotice(Window window, string prefix, string title, string detail, string brush)
            {
                var surface = Element<FrameworkElement>(window, prefix);
                var heading = Element<TextBlock>(window, prefix + "Title");
                var body = Element<TextBlock>(window, prefix + "Detail");
                Assert(surface.Visibility == Visibility.Visible && heading.Text.Contains(title, StringComparison.Ordinal) &&
                    body.Text.Contains(detail, StringComparison.Ordinal),
                    $"{prefix} expected '{title}' and '{detail}', got '{heading.Text}' and '{body.Text}' ({surface.Visibility})");
                Assert(heading.Foreground is SolidColorBrush actual && heading.FindResource(brush) is SolidColorBrush expected &&
                    actual.Color == expected.Color, $"{prefix} did not use {brush} for '{title}'");
            }

            void BothNotices(string title, string detail, string brush)
            {
                AssertNotice(main, "HomeRecordingNotice", title, detail, brush);
                AssertNotice(plan, "AutoRecordingNotice", title, detail, brush);
            }

            void NoStaleTarget()
            {
                Assert(!homeNext.Text.Contains(className, StringComparison.Ordinal) &&
                    !planNext.Text.Contains(className, StringComparison.Ordinal) &&
                    targetSkip.Visibility == Visibility.Collapsed && !targetSkip.IsEnabled,
                    "unconfirmed next class or its skip action remained visible");
            }

            void AssertReady()
            {
                Assert(Element<FrameworkElement>(main, "HomeRecordingNotice").Visibility == Visibility.Collapsed &&
                    Element<FrameworkElement>(plan, "AutoRecordingNotice").Visibility == Visibility.Collapsed &&
                    homeNext.Text.Contains(className, StringComparison.Ordinal) && planNext.Text.Contains(className, StringComparison.Ordinal) &&
                    targetSkip.IsEnabled && targetSkip.Visibility == Visibility.Visible,
                    "confirmed schedule did not restore its next class and targeted skip without a notice");
            }

            void AssertPlanRoute()
            {
                Assert(Element<FrameworkElement>(main, "RecordingPlanHost").IsVisible &&
                    Equals(Button(main, "RecordingPlanTab").Tag, "active") &&
                    !Element<FrameworkElement>(main, "RecordingManualHost").IsVisible && !plan.IsVisible,
                    "the home notice did not open the existing same-window automatic plan");
            }

            Apply(initial);
            BothNotices("未开启", "计划保留", "TeacherMutedBrush");
            Assert(homeAction.Visibility == Visibility.Collapsed, "ordinary initial disable displayed a recovery action");
            Apply(ready);
            AssertReady();
            Apply(recovering);
            BothNotices("正在恢复", "自动恢复", "TeacherWarningBrush");
            NoStaleTarget();
            Assert(homeAction.Visibility == Visibility.Collapsed && toggle.IsEnabled && Equals(toggle.Content, "关闭自动录课"),
                "automatic recovery incorrectly required intervention or prevented intentional disable");
            Apply(ready);
            AssertReady();

            Apply(review);
            BothNotices("待核对", reviewReason, "TeacherErrorBrush");
            NoStaleTarget();
            Assert(toggle.IsEnabled && Equals(toggle.Content, "开启自动录课"),
                "review state did not offer its manual enable control");
            foreach (var size in new[] { new Size(840, 600), new Size(1280, 720) })
            {
                var area = SystemParameters.WorkArea.Size;
                var viewport = new Size(Math.Min(size.Width, Math.Floor(area.Width)), Math.Min(size.Height, Math.Floor(area.Height)));
                if (viewport.Width < main.MinWidth || viewport.Height < main.MinHeight) viewport = size;
                SizeFixtureWindow(main, viewport);
                var actual = new Size(Math.Round(main.ActualWidth), Math.Round(main.ActualHeight));
                string stem = $"automatic-notice-{actual.Width:0}x{actual.Height:0}";
                if (actual != size) stem += $"-fallback-for-{size.Width:0}x{size.Height:0}";
                Checks.Add($"Recording notice viewport: requested {size.Width:0}×{size.Height:0} DIP; actual {actual.Width:0}×{actual.Height:0} DIP; " +
                    $"desktop work area {area.Width:0}×{area.Height:0} DIP; {(actual == size ? "exact viewport" : "desktop-constrained fallback")}");

                Click(main, "HomeNav");
                homeScroll.ScrollToTop();
                main.UpdateLayout();
                Snapshot(main, stem + "-home-review.png");
                AssertNoticeButtonReachable(main, homeAction);
                Click(main, "HomeRecordingNoticeAction");
                main.UpdateLayout();
                AssertPlanRoute();
                Assert(typeof(MainWindow).GetField("_recordingWindow", fields)!.GetValue(main) is null &&
                    Equals(toggle.Content, "开启自动录课") &&
                    Element<TextBlock>(plan, "AutomaticFeedbackText").Visibility == Visibility.Collapsed,
                    "home notice action opened manual recording or attempted to start recording");
                dayScroll.ScrollToTop();
                main.UpdateLayout();
                Snapshot(main, stem + "-plan-review.png");
                AssertNoticeButtonReachable(main, toggle);
            }
            Checks.Add("Confirmed ready, amber automatic recovery, and review reason render in both live WPF views; home recovery action only navigates to the existing plan.");

            Apply(ready);
            Apply(initial with { ClientId = clientId, Message = "用户关闭了自动录课" });
            BothNotices("已关闭", "计划保留", "TeacherMutedBrush");
            Assert(homeAction.Visibility == Visibility.Collapsed, "explicit own disable displayed a recovery action");
            Apply(initial);
            BothNotices("未开启", "计划保留", "TeacherMutedBrush");
            Apply(ready with { ClientId = Guid.NewGuid() });
            Apply(initial);
            BothNotices("未开启", "计划保留", "TeacherMutedBrush");

            Apply(ready);
            markUnavailable.Invoke(client, [null, null]);
            BothNotices("待确认", "重新连接", "TeacherMutedBrush");
            NoStaleTarget();
            Assert(!toggle.IsEnabled && !daySkip.IsEnabled, "lost backend enabled actions without a status receipt");
            Apply(initial);
            BothNotices("重新开启", "后台已重启", "TeacherWarningBrush");
            Assert(homeAction.Visibility == Visibility.Visible && toggle.IsEnabled && Equals(toggle.Content, "开启自动录课"),
                "restart did not offer the existing manual enable flow");
            Apply(initial);
            BothNotices("重新开启", "后台已重启", "TeacherWarningBrush");
            NoStaleTarget();
            Snapshot(main, "automatic-notice-plan-backend-restart.png");
            Apply(ready);
            AssertReady();
            Checks.Add("Fresh empty-owner disable only after this client's confirmed enable denotes restart; repeated snapshots preserve it; initial, explicit or other-client disable stays neutral.");

            Apply(ready with { NextState = "Suspended", SuspendedByMode = true });
            BothNotices("模式已暂停", "计划保留", "TeacherMutedBrush");
            NoStaleTarget();
            Assert(homeAction.Visibility == Visibility.Collapsed, "mode pause displayed a recovery action");
            Apply(ready with { NextState = "SkippedToday", SkipDate = date });
            BothNotices("今天余下的自动录课已跳过", "计划保留", "TeacherMutedBrush");
            NoStaleTarget();
            Assert(daySkip.IsEnabled && Equals(daySkip.Content, "恢复今天的自动录课") &&
                homeAction.Visibility == Visibility.Collapsed, "today's intentional pause lost its own return action");

            var manual = new RecordingState("Recording", "手动录课", Seconds: 12,
                Control: new("Manual", Guid.NewGuid(), "", 0, 0));
            Apply(review, manual);
            Click(main, "HomeNav");
            Assert(Element<TextBlock>(main, "RecordingHomeTitle").Text.Contains("手动录课进行中", StringComparison.Ordinal) &&
                Button(main, "RecordingHomeButton").IsEnabled, "automatic warning obscured active manual recording");
            BothNotices("待核对", reviewReason, "TeacherErrorBrush");
            Click(main, "RecordingHomeButton");
            main.UpdateLayout();
            var manualView = (RecordingWindow)typeof(MainWindow).GetField("_recordingWindow", fields)!.GetValue(main)!;
            Assert(Element<FrameworkElement>(main, "RecordingManualHost").IsVisible &&
                Button(manualView, "RecordPause").IsVisible && Button(manualView, "RecordPause").IsEnabled &&
                Button(manualView, "RecordStop").IsVisible && Button(manualView, "RecordStop").IsEnabled,
                "automatic warning removed pause or stop from the real manual workspace");
            Checks.Add("Exam mode and intentional day skip remain neutral and preserve the plan; active manual recording retains independent pause and stop controls.");
        }
        finally
        {
            main.Close();
            foreach (string suffix in new[] { ".recording.json", ".recording-preview.json", ".recording-plans.json" })
                File.Delete(preferences.Replace(".startup.json", suffix, StringComparison.Ordinal));
        }
    }

    private static void AssertNoticeButtonReachable(Window window, Button button)
    {
        button.BringIntoView();
        window.UpdateLayout();
        Reachable(window, button);
        var center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), window);
        Assert(button.IsEnabled && window.InputHitTest(center) is DependencyObject hit &&
            (ReferenceEquals(hit, button) || button.IsAncestorOf(hit)), $"{button.Name} centre is not a usable hit target");
    }
}
