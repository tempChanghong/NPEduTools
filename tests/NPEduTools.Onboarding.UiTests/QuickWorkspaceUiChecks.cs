using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunQuickWorkspaceLayoutChecks()
    {
        CheckQuickClassroomActions();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        string pipe = "NPEduTools.Test.quick-workspace." + Guid.NewGuid().ToString("N");
        int studies = 0, pauses = 0, additions = 0, managed = 0;
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => managed++, () => { })
        { AddShortcut = () => additions++ };
        var main = IsolatedMainWindow(pipe);
        T Control<T>(string name) where T : FrameworkElement => (T)quick.FindName(name);
        void Invoke(string name, params object?[] args) => typeof(QuickAccessWindow).GetMethod(name, flags)!.Invoke(quick, args);
        void Field(string name, object value) => typeof(QuickAccessWindow).GetField(name, flags)!.SetValue(quick, value);
        var panel = Control<Border>("PanelSurface");
        try
        {
            quick.Show(); quick.UpdateLayout();
            quick.SetStudyAction(() => studies++);
            quick.SetRecordingActions(() => { }, (action, _, _) => { if (action == "pause") pauses++; }, () => { }, _ => Task.CompletedTask);
            var active = new RecordingState("Recording", "录制进行中", Seconds: 120, Control: new("Manual", Guid.NewGuid(), "", 0, 0));
            quick.UpdateStudy("当前没有自习任务", "可开始手动自习", "下次学校自习 · 时间待确认", "开始自习", false);
            quick.UpdateClassroomMode(new("日常模式", "自动录课按原有启用状态与计划判断。", "日常", false));
            quick.UpdateRecording(active);
            quick.Update(new TouchAssistState(true, false, false, "放映触摸辅助运行中"), "PPT 辅助已开启", true, "就绪", true);
            quick.OpenPanel(); quick.UpdateLayout();
            var pptPause = Control<Button>("PauseButton");
            var pptBounds = pptPause.TransformToAncestor(panel).TransformBounds(new Rect(pptPause.RenderSize));
            Assert(pptPause.IsVisible && pptBounds.Bottom <= panel.ActualHeight - 45,
                "the PPT pause action was below the first visible classroom-tool screen");
            Assert(Control<StackPanel>("TaskStack").Children[0] == Control<Border>("RecordingCard"), "active recording is not first");
            Reachable(quick, Control<Button>("RecordingPause")); Reachable(quick, Control<Button>("RecordingStop"));
            var original = Control<Button>("RecordingPause").TranslatePoint(new Point(), quick);
            quick.UpdateStudy("学校自习进行中", "已收到最新采样", "", "查看学校自习", true); quick.UpdateLayout();
            Assert(Control<Button>("RecordingPause").TranslatePoint(new Point(), quick) == original, "status update moved controls under pointer");
            Click(quick, "RecordingPause"); Assert(pauses == 1, "recording action was lost");
            quick.Collapse(false); quick.OpenPanel(); quick.UpdateLayout();
            Assert(Control<StackPanel>("TaskStack").Children[0] == Control<Border>("StudyCard"), "study priority not applied after reopening");
            Reachable(quick, Control<Button>("StudyButton"));
            Snapshot(quick, "quick-two-tasks.png", Control<Grid>("SidebarFrame"));
            CheckSelection("课堂工具", "RailTools");
            Assert(Control<Border>("StudyLiveMark").IsVisible && Control<Border>("RecordingLiveMark").IsVisible &&
                Control<TextBlock>("RecordingTitle").Text == "手动录课" &&
                !Control<TextBlock>("RecordingStatus").Text.Contains("手动录课") &&
                Equals(Control<Button>("RecordingButton").Content, "管理录课"), "recording owner or destination is ambiguous");
            var ctrl = System.Windows.Input.ModifierKeys.Control;
            Invoke("SwitchPanelPage", ctrl, false);
            Invoke("SwitchPanelPage", ctrl, true);
            Assert(Control<ScrollViewer>("ShortcutsPage").IsVisible && Control<TextBlock>("PanelTitle").Text == "我的快捷",
                "Ctrl+Tab did not switch once or auto-repeat switched back");
            Invoke("SwitchPanelPage", ctrl | System.Windows.Input.ModifierKeys.Shift, false);
            Assert(Control<ScrollViewer>("ToolsPage").IsVisible && Control<TextBlock>("PanelTitle").Text == "课堂工具",
                "Ctrl+Shift+Tab did not return to classroom tools");
            Checks.Add("Ctrl+Tab switches pages once, ignores repeats, and Ctrl+Shift+Tab switches back");
            Click(quick, "StudyButton"); Assert(studies == 1 && panel.Visibility == Visibility.Collapsed, "study navigation leaves panel open or invokes twice");
            quick.UpdateRecording(active, false);
            Assert(Control<Border>("RecordingLiveMark").Visibility == Visibility.Collapsed &&
                Control<Grid>("RecordingControls").Visibility == Visibility.Collapsed && !Control<Button>("RecordingPause").IsEnabled,
                "unknown recording exposes live controls");
            Click(quick, "RecordingPause"); Assert(pauses == 1, "late queued click controls unconfirmed recording");
            quick.UpdateRecording(active with { Phase = "Saving" });
            Click(quick, "RecordingPause"); Assert(pauses == 1, "busy recording accepts a queued pause");
            var timed = active with { Control = active.Control! with { Owner = "Automatic", HardDeadline = 1 } };
            quick.UpdateRecording(timed);
            Assert(Control<TextBlock>("RecordingDeadline").Visibility == Visibility.Visible &&
                Control<TextBlock>("RecordingDeadline").Text.Contains("最多还能录制"), "automatic cutoff hidden in a tooltip");
            quick.UpdateRecording(active with { Error = "本场不能停止" }, true,
                new SidebarStop(active.Control!, SidebarStopPhase.Rejected, Stopwatch.GetTimestamp()));
            Assert(Control<TextBlock>("RecordingProblem").Text == "本场不能停止" &&
                Control<TextBlock>("RecordingDeadline").Visibility == Visibility.Collapsed, "stop rejection lost its reason or kept a stale cutoff");
            var uncertain = new SidebarStop(active.Control!, SidebarStopPhase.Unconfirmed, Stopwatch.GetTimestamp());
            quick.UpdateRecording(new RecordingState("Saved", "视频已保存"));
            Assert(Equals(Control<Button>("RecordingButton").Content, "核对状态") &&
                !Control<TextBlock>("RecordingStatus").Text.Contains("已保存"), "missing video path offered a saved file");
            quick.UpdateRecording(active, false, uncertain);
            Assert(Control<TextBlock>("RecordingProblem").Visibility == Visibility.Collapsed, "stale failure retained");
            Assert(Control<TextBlock>("RecordingStatus").Text.Contains("无法确认"), "offline status claimed a live recording");
            quick.UpdateRecording(active, true, uncertain);
            Assert(Control<TextBlock>("RecordingStatus").Text == "本场仍在录制", "fresh recording hidden behind old stop uncertainty");
            quick.UpdateRecording(active with { Phase = "Paused" }, true, uncertain);
            Assert(Control<TextBlock>("RecordingStatus").Text.StartsWith("本场已暂停"), "paused session reported as recording");
            quick.UpdateRecording(active with { Phase = "Paused" });
            Assert(Control<Button>("RecordingPause").Content.ToString() == "继续", "pause/resume label does not recover");
            Checks.Add("Current tasks precede tools, open controls never move under input, study navigation collapses, recording pause/recovery remain independent");

            var sends = new List<Guid>();
            var pendingSkip = new TaskCompletionSource();
            quick.SetRecordingActions(() => { }, (_, _, _) => { }, () => { }, session =>
            {
                sends.Add(session);
                return pendingSkip.Task;
            });
            var schedule = new AutomaticRecordingState(true, Guid.NewGuid(), "自动录课已开启", null, [], NextState: "Ready");
            var automatic = active with { Control = new("Automatic", Guid.NewGuid(), "auto", 0, 0) };
            quick.UpdateAutomaticRecording(schedule, true);
            quick.UpdateRecording(automatic);
            quick.OpenPanel();
            var details = Control<Expander>("AutomaticRecordingDetails");
            details.IsExpanded = true;
            quick.UpdateLayout();
            var review = Control<WorkspaceReview>("AutomaticReview");
            Click(quick, "AutomaticSkipDay");
            Assert(review.IsVisible && sends.Count == 0, "sidebar sent skip-day before confirmation");
            Click(quick, "RailShortcuts");
            Assert(!review.IsVisible && Control<ScrollViewer>("ShortcutsPage").IsVisible && sends.Count == 0,
                "switching tabs retained a recording confirmation");
            Click(quick, "RailTools");
            Click(quick, "AutomaticSkipDay");
            review.CancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(!review.IsVisible && Control<Border>("PptQuickStrip").IsVisible &&
                Control<Button>("AutomaticSkipDay").IsVisible && sends.Count == 0, "cancel did not restore tools");
            Click(quick, "AutomaticSkipDay");
            Assert(review.IsVisible, "cancel prevented a fresh confirmation");
            quick.Collapse(false);
            Assert(review.Visibility == Visibility.Collapsed, "hidden sidebar retained review");
            quick.OpenPanel(); details.IsExpanded = true; quick.UpdateLayout();
            Click(quick, "AutomaticSkipDay");
            quick.UpdateRecording(active);
            Assert(!review.IsVisible && sends.Count == 0, "manual session inherited automatic confirmation");
            quick.UpdateRecording(automatic);
            Click(quick, "AutomaticSkipDay");
            quick.UpdateLayout();
            Assert(!Control<ScrollViewer>("ToolsPage").IsVisible && !Control<Border>("PptQuickStrip").IsVisible &&
                review.CancelButton.TranslatePoint(new Point(), review).Y == review.AcceptButton.TranslatePoint(new Point(), review).Y &&
                review.AcceptButton.TranslatePoint(new Point(review.AcceptButton.ActualWidth, review.AcceptButton.ActualHeight), quick).Y <= quick.ActualHeight,
                "skip review overlaps classroom tools or actions wrapped outside the panel");
            Snapshot(quick, "quick-skip-review.png", Control<Grid>("SidebarFrame"));
            review.AcceptButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Click(quick, "AutomaticSkipDay");
            Assert(sends.SequenceEqual(new[] { automatic.Control!.SessionId }), "duplicate or unbound skip command");
            pendingSkip.SetException(new InvalidOperationException("提交结果待核对"));
            PumpUntil(() => Control<TextBlock>("AutomaticFeedback").Text.Contains("待核对"), "lost local feedback");
            quick.UpdateAutomaticRecording(schedule with { NextState = "SkippedToday" }, true);
            Assert(!Control<Button>("AutomaticSkipDay").IsVisible && !Control<TextBlock>("AutomaticFeedback").IsVisible, "skip or old error still visible after receipt");
            quick.UpdateAutomaticRecording(schedule, true);
            quick.UpdateRecording(active);
            Click(quick, "AutomaticSkipDay");
            Assert(sends.Count == 2 && sends.Last() == Guid.Empty && !review.IsVisible, "manual recording treated as stop target");
            details.IsExpanded = false;
            quick.Collapse(false);
            Checks.Add("Sidebar skip cancels on hide or session change, binds one request to the reviewed recording and reports failure in place");

            typeof(MainWindow).GetField("_quick", flags)!.SetValue(main, quick);
            var collapse = (Button)main.FindName("CollapseToEdgeButton");
            var caption = (TextBlock)main.FindName("CollapseToEdgeLabel");
            void RefreshEntry() => typeof(MainWindow).GetMethod("RefreshSidebarVisibility", flags)!.Invoke(main, null);
            quick.EntryVisibilityChanged += RefreshEntry;
            try
            {
                RefreshEntry();
                Assert(caption.Text == "收起到屏边" && System.Windows.Automation.AutomationProperties.GetName(collapse) == caption.Text,
                    "caption and accessible name disagree about the visible rail");
                quick.SetAutoHidden(true);
                Assert(caption.Text == "收起主窗" && collapse.ToolTip.ToString()!.Contains("保持打开"),
                    "an unavailable rail or missing tray was advertised");
                typeof(MainWindow).GetField("_canRestoreWithLaunch", flags)!.SetValue(main, true);
                RefreshEntry();
                Assert(collapse.ToolTip.ToString()!.Contains("重新打开 NPEduTools"), "the launch-only return path was omitted");
                quick.SetAutoHidden(false);
                Assert(caption.Text == "收起到屏边", "rail restoration did not restore the collapse caption");
            }
            finally
            {
                quick.EntryVisibilityChanged -= RefreshEntry;
                typeof(MainWindow).GetField("_canRestoreWithLaunch", flags)!.SetValue(main, false);
            }
            var school = StudyFixture("Active", 10) with { Execution = new("Schedule", "Active", Guid.NewGuid(), "", true, null, null, true) };
            void MainInvoke(string method, object? state) => typeof(MainWindow).GetMethod(method, flags)!.Invoke(main, [state]);
            MainInvoke("UpdateStudyHome", school);
            var homeStatus = (TextBlock)main.FindName("StudyHomeStatus");
            Assert(homeStatus.Text.Contains("已收到最新采样") && Control<TextBlock>("StudyStatus").Text == homeStatus.Text,
                "sidebar does not use homepage's verified study facts");
            Assert(Control<TextBlock>("StudyNext").Text == "下一次定时自习：" + ((TextBlock)main.FindName("StudyHomeNext")).Text,
                "the sidebar lost the schedule label or diverged from the home row");
            MainInvoke("UpdateStudyHome", school with { ClockReady = false });
            Assert(Control<TextBlock>("StudyTitle").Text.Contains("待确认") && !Control<TextBlock>("StudyStatus").Text.Contains("已收到最新采样"), "clock loss retains healthy study state");
            MainInvoke("UpdateStudyHome", null); MainInvoke("UpdateWorkspaceManual", null);
            Assert(Control<TextBlock>("StudyTitle").Text.Contains("待确认"), "disconnect claims no study task");
            quick.Update(null, "PPT 后台待确认", false, "ClassIsland 待确认", false);
            Assert(Control<Button>("RailTools").ToolTip.ToString() == "课堂工具（Ctrl+Tab 切换）" && Control<System.Windows.Shapes.Ellipse>("RailStatusDot").ToolTip.ToString()!.Contains("PPT"),
                "PPT status masquerades as overall health");
            Checks.Add("Main and sidebar share study presentation; clock/pipe loss withdraws live assertions; PPT dot is scoped to PPT only");

            foreach (double density in new[] { .8, .9, 1d })
            {
                quick.SetDensity(density);
                quick.Collapse(false); quick.SetCompact(false); quick.UpdateLayout();
                foreach (string name in new[] { "EdgeHandle", "RailFold", "RailTools", "RailShortcuts", "RailSecRandom", "RailSettings" })
                    CheckTouchTarget(name);
                quick.OpenPanel(); quick.UpdateLayout();
                foreach (string name in new[] { "EdgeHandle", "CollapseButton", "RailTools", "RailShortcuts", "LayoutButton" })
                    CheckTouchTarget(name);
                Click(quick, "RailShortcuts"); quick.UpdateLayout();
                CheckTouchTarget("ManageShortcutsButton");
                CheckTouchTarget("LayoutButton");
                CheckTouchTarget("CollapseButton");
                Click(quick, "RailTools"); quick.UpdateLayout();
                Assert(!Button(quick, "ManageShortcutsButton").IsVisible, "shortcut management leaked into classroom tools");
                Click(quick, "LayoutButton"); quick.UpdateLayout();
                foreach (string name in new[] { "LayoutBack", "LayoutLeft", "LayoutRight", "LayoutShape", "LayoutMove" })
                    CheckTouchTarget(name);
                Invoke("SwitchPanelPage", ctrl, false);
                Assert(Control<Grid>("LayoutOptions").IsVisible, "Ctrl+Tab left layout options");
                Assert(!Control<Button>("HideSidebarLayout").IsEnabled && Control<TextBlock>("HideUnavailable").IsVisible,
                    "without a recovery route, layout did not explain the disabled Hide action");
                if (density == .8) Snapshot(quick, "screen-edge-layout-options.png", Control<Grid>("SidebarFrame"));
            }
            quick.Collapse(false);
            var handle = quick.PointToScreen(QuickHandleCenter(quick));
            Invoke("BeginHandlePress", handle); Invoke("CancelHandlePress", true); Invoke("FinishHandlePress");
            Assert(panel.Visibility == Visibility.Collapsed, "cancelled capture executes click");
            Invoke("BeginHandlePress", handle); Invoke("FinishHandlePress");
            Invoke("BeginHandlePress", handle); Invoke("CancelHandlePress", true);
            var settled = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            PumpUntil(() => settled.Task.IsCompleted, "queued tap cancellation did not settle");
            Assert(panel.Visibility == Visibility.Collapsed, "earlier queued tap survived newer cancelled gesture");
            Checks.Add("Actual transformed rail, header and layout buttons stay at least 44 DIP at each supported density; old or cancelled taps cannot reopen a panel");

            void CheckSelection(string title, string railName)
            {
                var rail = Control<Button>(railName);
                Assert(Control<TextBlock>("PanelTitle").Text == title &&
                    System.Windows.Automation.AutomationProperties.GetItemStatus(rail) == "当前页" &&
                    quick.FindName("PanelTabs") is null && quick.FindName("HideSidebarHeader") is null,
                    "rail selection, header, or layout-only hiding regressed");
                var chrome = (Border)rail.Template.FindName("Chrome", rail);
                var marker = (Border)rail.Template.FindName("ActiveBar", rail);
                Assert(marker.IsVisible && marker.HorizontalAlignment ==
                    (RelativeBounds(rail, quick).Left < RelativeBounds(panel, quick).Left ? HorizontalAlignment.Right : HorizontalAlignment.Left),
                    "active marker does not face the panel");
                Assert(Equals(chrome.Background, rail.FindResource("TeacherSelectedBrush")) &&
                    Equals(rail.Foreground, rail.FindResource("TeacherSelectedTextBrush")) && marker.Width == 2 &&
                    Equals(marker.Background, rail.Foreground), "selected rail lost its light fill and inward marker");
                var resources = Application.Current.Resources;
                try
                {
                    App.SetTeacherContrast(resources, true);
                    quick.UpdateLayout();
                    Assert(((SolidColorBrush)chrome.Background).Color == SystemColors.HighlightColor &&
                        ((SolidColorBrush)rail.Foreground).Color == SystemColors.HighlightTextColor &&
                        ((SolidColorBrush)marker.Background).Color == SystemColors.HighlightTextColor,
                        "selected rail and marker did not follow the system palette");
                }
                finally { App.SetTeacherContrast(resources, false); }
                Checks.Add($"{railName} selects {title} with system colors and an inward marker");
            }

            void CheckTouchTarget(string name)
            {
                var button = Control<Button>(name);
                var start = button.TranslatePoint(new Point(), quick);
                var end = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), quick);
                Assert(button.IsVisible && end.X - start.X >= 43.5 && end.Y - start.Y >= 43.5 &&
                    start.X >= 0 && start.Y >= 0 && end.X <= quick.ActualWidth + 1 && end.Y <= quick.ActualHeight + 1,
                    $"touch target is too small or clipped at the selected density: {name}, bounds={start} to {end}");
            }

            quick.SetCompact(true);
            foreach (bool left in new[] { true, false })
            {
                quick.SetSide(left);
                quick.UpdateLayout();
                var area = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(quick).Handle).WorkingArea;
                foreach (int y in new[] { area.Top, area.Top + area.Height / 2, area.Bottom })
                {
                    var start = quick.PointToScreen(QuickHandleCenter(quick));
                    Invoke("BeginHandlePress", start);
                    Invoke("TrackHandlePress", new Point(start.X, y));
                    Invoke("FinishHandlePress");
                    quick.UpdateLayout();
                    var anchor = quick.PointToScreen(QuickHandleCenter(quick));
                    Assert(Math.Abs(anchor.Y - start.Y) > 10 && !panel.IsVisible && !Button(quick, "RailTools").IsVisible,
                        "handle drag did not move the compact anchor or triggered a click");
                    Click(quick, "EdgeHandle");
                    quick.UpdateLayout();
                    CheckTouchTarget("EdgeHandle");
                    Assert(Button(quick, "RailTools").IsVisible && !panel.IsVisible &&
                        (quick.PointToScreen(QuickHandleCenter(quick)) - anchor).Length <= 2,
                        "opening the compact rail moved the main handle");
                    Click(quick, "EdgeHandle");
                    quick.UpdateLayout();
                    Assert(!Button(quick, "RailTools").IsVisible && (quick.PointToScreen(QuickHandleCenter(quick)) - anchor).Length <= 2,
                        "closing the compact rail moved the main handle");
                }
            }
            Checks.Add("Left and right compact handles drag and toggle at the top, middle and bottom without moving the anchor");
            quick.SetSide(System.Windows.Forms.Cursor.Position.X > System.Windows.Forms.Screen.PrimaryScreen!.Bounds.Width / 2); quick.UpdateLayout();
            Field("_handleActivity", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency);
            var edge = Control<Button>("EdgeHandle");
            var anchorBefore = quick.PointToScreen(QuickHandleCenter(quick));
            void CheckPhase(string text)
            {
                quick.UpdateLayout();
                var caption = Control<TextBlock>("HandleRecordingText");
                Assert(caption.IsVisible && caption.Text == text && Control<TextBlock>("HandleRecordingMark").IsVisible &&
                    !Control<TextBlock>("RailModeText").IsVisible && !Control<Image>("HandleLogo").IsVisible &&
                    System.Windows.Automation.AutomationProperties.GetItemStatus(edge).Contains(text) &&
                    (quick.PointToScreen(QuickHandleCenter(quick)) - anchorBefore).Length <= 2 &&
                    Control<Border>("Rail").Opacity == 1, "compact handle lost or moved its recording status: " + text);
            }
            foreach (var (phase, text) in new[] { ("Starting", "准备中"), ("Recording", "录制中"), ("Pausing", "暂停中"),
                ("Paused", "已暂停"), ("Saving", "保存中"), ("Unconfirmed", "待核对"), ("Failed", "未完成") })
            {
                quick.UpdateRecording(active with { Phase = phase });
                Invoke("RefreshHandleOpacity");
                CheckPhase(text);
            }
            quick.UpdateRecording(timed);
            quick.UpdateClassroomMode(new("考试模式", "自动录课暂停", "考试", false));
            CheckPhase("录制中");
            Assert(edge.ToolTip.ToString()!.Contains("考试模式"), "recording hid the current classroom mode");
            Snapshot(quick, "quick-handle-recording.png", Control<Grid>("SidebarFrame"));
            quick.UpdateRecording(timed, false);
            CheckPhase("待核对");
            quick.UpdateRecording(timed with { Phase = "Saved" });
            CheckPhase("待核对");
            var saved = timed with { Phase = "Saved", OutputFile = "test.mp4" };
            quick.UpdateRecording(saved);
            CheckPhase("已保存");
            Field("_handleResultAt", Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
            quick.UpdateRecording(saved);
            PumpUntil(() => Control<TextBlock>("RailModeText").IsVisible, "repeated result kept the recording mark forever");
            quick.UpdateRecording(saved);
            Assert(Control<TextBlock>("RailModeText").Text == "考试" && Control<Image>("HandleLogo").IsVisible &&
                !Control<TextBlock>("HandleRecordingText").IsVisible &&
                string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetItemStatus(edge)),
                "settled recording did not restore the latest mode");
            Checks.Add("Compact rail shows recording phases without displacing the handle, then restores the latest classroom mode.");
            quick.UpdateRecording(new("Idle", "就绪"));
            PumpUntil(() => Control<Border>("Rail").Opacity == .6, "idle timer did not fade compact handle");
            Assert(Control<Border>("Rail").Opacity == .6, "idle compact handle is not translucent");
            Snapshot(quick, "quick-idle-handle.png");
            Invoke("BeginHandlePress", quick.PointToScreen(new Point(30, 30))); Assert(Control<Border>("Rail").Opacity == 1, "input starts with faded handle"); Invoke("CancelHandlePress", true);
            quick.SetAutoHidden(true); quick.UpdateStudy("学校自习进行中", "新鲜状态", "", "查看学校自习", true); quick.UpdateRecording(active);
            Assert(!quick.IsVisible, "background refresh restored rail over fullscreen");
            quick.SetAutoHidden(false); quick.UpdateLayout();
            Assert(Control<Button>("RailTools").Visibility == Visibility.Collapsed && Control<Border>("Rail").Opacity == 1, "full-hide lost compact mode or restored invisibly");
            quick.SetCompact(false); Field("_handleActivity", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency); Invoke("RefreshHandleOpacity");
            Assert(Control<Border>("Rail").Opacity == 1, "full rail fades functional buttons");
            Checks.Add("Idle compact handle alone fades to 60 percent; input restores opacity; fullscreen hides completely, status updates cannot revive it, compact preference survives");

            CheckSidebarDrawWait(quick);
            quick.SetShortcuts([]);
            quick.OpenPanel(); Click(quick, "RailShortcuts"); quick.UpdateLayout();
            var missing = new ShortcutEntry(Guid.NewGuid(), "课件", "file", "课堂课件与教学资料汇总.pdf");
            quick.SetShortcutStatus("读取失败", false, missing, true);
            quick.UpdateLayout();
            Assert(Control<StackPanel>("ShortcutsEmpty").IsVisible && Control<Button>("ManageShortcutsButton").IsVisible &&
                Control<Button>("QuickAddShortcut").Visibility == Visibility.Collapsed && !Control<Button>("ShortcutRepair").IsVisible &&
                Control<TextBlock>("ShortcutEmptyTitle").Text == "无法读取快捷项" &&
                Control<TextBlock>("ShortcutEmptyHint").Text.Contains("重新读取"),
                "a read failure was presented as an empty editable list");
            Snapshot(quick, "quick-shortcuts-unreadable.png");
            quick.SetShortcutStatus("", true, null);
            quick.UpdateLayout();
            Assert(Control<Button>("QuickAddShortcut").Visibility == Visibility.Visible &&
                Control<TextBlock>("ShortcutEmptyTitle").Text == "还没有快捷项", "empty list did not recover");
            Snapshot(quick, "quick-shortcuts-empty.png");
            Click(quick, "QuickAddShortcut");
            Assert(additions == 1 && !panel.IsVisible, "add did not hand off directly to the editor");
            Checks.Add("An unreadable shortcut catalog offers recovery, and adding returns after a successful empty read.");

            const string longName = "课堂课件与教学资料汇总";
            quick.SetShortcuts([
                new(Guid.NewGuid(), "文件资源管理器", "app", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")),
                new(Guid.NewGuid(), "本周课表", "file", "课表.xlsx"),
                new(Guid.NewGuid(), longName, "file", "教学资料.pdf"),
                new(Guid.NewGuid(), "班级主页", "url", "https://class.example/"),
                new(Guid.NewGuid(), "实验演示", "file", "实验.mp4"),
                new(Guid.NewGuid(), "听力练习", "file", "Unit 3.mp3"),
                new(Guid.NewGuid(), "期末复习与错题讲评", "file", "复习.pptx"),
                new(Guid.NewGuid(), "教学资源库", "url", "https://lib.example/")]);
            quick.SetSide(true); quick.SetDensity(.8); quick.OpenPanel(); Click(quick, "RailShortcuts"); quick.UpdateLayout(); Invoke("RefreshShortcutColumns");
            var grid = FindQuickGrid(Control<ItemsControl>("ShortcutItems"));
            Assert(grid.Columns == 2, "normal shortcut viewport lost two columns");
            var label = Descendants<TextBlock>(grid).Single(t => t.Text == longName);
            Assert(label.ActualHeight >= 2 * label.LineHeight - 1 && label.ActualHeight <= 2 * label.LineHeight + 1,
                "long shortcut title did not use two lines");
            var icons = Descendants<ShortcutIcon>(grid).ToArray();
            Assert(icons.Length == 8, "shortcuts did not all use the shared icon");
            PumpUntil(() => icons.Any(icon => ((Image)icon.FindName("NativeIcon")).Source is { IsFrozen: true }),
                "local app did not load its native icon");
            Assert(icons.Count(icon => ((Border)icon.FindName("TypeTile")).IsVisible) == 7, "native icon obscured another shortcut");
            Checks.Add("Loaded a local Windows application icon without opening the program; shared file and web icons remained visible");
            Snapshot(quick, "quick-shortcuts.png", Control<Grid>("SidebarFrame"));
            CheckSelection("我的快捷", "RailShortcuts");
            // 470 x 600 physical pixels at 200%, with the native touch receiver left in place.
            PumpUntil(() => panel.Opacity >= .999, "the shortcut panel never finished opening");
            var frame = Control<Grid>("SidebarFrame");
            var side = (ColumnDefinition)quick.FindName("RightColumn");
            var originalFrame = (frame.Width, frame.Height, Column: side.Width);
            side.Width = new GridLength(side.Width.Value - (frame.Width - 235) / .8);
            frame.Width = 235;
            frame.Height = 300;
            quick.UpdateLayout();
            var shortcutPage = Control<ScrollViewer>("ShortcutsPage");
            var title = Control<TextBlock>("PanelTitle");
            var status = Control<TextBlock>("ShortcutStatus");
            var repair = Control<Button>("ShortcutRepair");
            var manage = Control<Button>("ManageShortcutsButton");
            var layout = Control<Button>("LayoutButton");
            var headerCollapse = Control<Button>("CollapseButton");
            Snapshot(quick, "quick-narrow-shortcuts.png", frame);
            Assert(!title.IsVisible && manage.IsVisible && RelativeBounds(manage, quick).Right <= RelativeBounds(layout, quick).Left + .01 &&
                RelativeBounds(layout, quick).Right <= RelativeBounds(headerCollapse, quick).Left + .01 &&
                RelativeBounds(manage, quick).Bottom <= RelativeBounds(shortcutPage, quick).Top &&
                !Control<StackPanel>("ShortcutsPanelFooter").IsVisible,
                $"narrow shortcut header or empty footer is mislaid: {title.IsVisible} {RelativeBounds(manage, quick)} {RelativeBounds(layout, quick)} {RelativeBounds(headerCollapse, quick)} {RelativeBounds(shortcutPage, quick)}");
            var firstCard = RelativeBounds((FrameworkElement)grid.Children[0], quick);
            var thirdCard = RelativeBounds((FrameworkElement)grid.Children[2], quick);
            var offset = shortcutPage.VerticalOffset;
            var originalViewport = shortcutPage.ViewportHeight;
            var retry = Control<Button>("ShortcutRetry");
            quick.SetShortcutStatus("暂时无法读取文件", true, missing, true, retry: () => { });
            quick.UpdateLayout();
            Snapshot(quick, "quick-narrow-repair.png", frame);
            Assert(Equals(repair.Content, "修改位置") && Equals(retry.Content, "重试") &&
                Equals(retry.Background, retry.FindResource("TeacherAccentBrush")) &&
                RelativeBounds(status, quick).Bottom <= RelativeBounds(repair, quick).Top &&
                status.ActualWidth >= 8 * status.FontSize && status.ActualHeight >= 16 &&
                Control<TextBlock>("ShortcutFileStem").Text + Control<TextBlock>("ShortcutFileTail").Text == missing.Target &&
                RelativeBounds(Control<DockPanel>("ShortcutFile"), quick).Bottom <= RelativeBounds(repair, quick).Top &&
                RelativeBounds(repair, quick).Right < RelativeBounds(retry, quick).Left &&
                Math.Abs(repair.ActualWidth - retry.ActualWidth) <= 1.1 &&
                originalViewport > shortcutPage.ViewportHeight && offset == shortcutPage.VerticalOffset &&
                firstCard == RelativeBounds((FrameworkElement)grid.Children[0], quick) &&
                firstCard.Height >= 43.5 && thirdCard.Bottom <= RelativeBounds(shortcutPage, quick).Bottom + 1,
                $"compact error moved the list or cropped a target: third bottom {thirdCard.Bottom}, list bottom {RelativeBounds(shortcutPage, quick).Bottom}, status {status.ActualHeight}, buttons {repair.ActualWidth}/{retry.ActualWidth}");
            foreach (var action in new[] { retry, repair, manage, layout, headerCollapse })
            {
                var bounds = RelativeBounds(action, quick);
                Assert(bounds.Width >= 43.5 && bounds.Height >= 43.5 && RelativeBounds(panel, quick).Contains(bounds),
                    $"compact shortcut action clipped or too small: {action.Name} {bounds}");
            }
            try
            {
                App.SetTeacherContrast(Application.Current.Resources, true);
                quick.UpdateLayout();
                Assert(((SolidColorBrush)retry.Background).Color == SystemColors.HighlightColor &&
                    ((SolidColorBrush)retry.Foreground).Color == SystemColors.HighlightTextColor,
                    "shortcut retry ignored the system contrast palette");
            }
            finally { App.SetTeacherContrast(Application.Current.Resources, false); }
            var extended = missing with { Target = "高三数学期末总复习专题辅导与例题详解（教师专用）.pptx" };
            quick.SetShortcutStatus("暂时无法读取文件", true, extended, true, retry: () => { });
            quick.UpdateLayout();
            Snapshot(quick, "quick-long-file.png", frame);
            Assert(Control<TextBlock>("ShortcutFileTail").Text.EndsWith("专用）.pptx", StringComparison.Ordinal) &&
                RelativeBounds(panel, quick).Contains(RelativeBounds(Control<TextBlock>("ShortcutFileTail"), quick)) &&
                System.Windows.Automation.AutomationProperties.GetName(status).Contains(extended.Target),
                "the extension or the accessible file name was lost");
            shortcutPage.ScrollToEnd();
            quick.UpdateLayout();
            double endOffset = shortcutPage.VerticalOffset;
            quick.SetShortcutStatus("正在等待 Windows 打开课件…", true, null, waiting: true);
            quick.UpdateLayout();
            Assert(endOffset > 0 && Math.Abs(endOffset - shortcutPage.VerticalOffset) < .1 && !retry.IsVisible,
                "a pending retry moved the last shortcut or kept a stale action");
            quick.SetShortcutStatus("暂时无法读取文件", true, missing, true, retry: () => { });
            quick.UpdateLayout();
            Assert(Math.Abs(endOffset - shortcutPage.VerticalOffset) < .1, "a repeated failure moved the last shortcut");
            shortcutPage.ScrollToTop();
            quick.SetShortcutStatus("", true, null);
            frame.Width = originalFrame.Width;
            frame.Height = originalFrame.Height;
            side.Width = originalFrame.Column;
            quick.UpdateLayout();
            Assert(title.Text == "我的快捷" && !repair.IsVisible, "shortcut title or footer did not recover");
            Checks.Add("Compact 235x300 DIP frame: management in the header, stable cards and two equal-width recovery buttons below the reason and file name.");
            Control<ItemsControl>("ShortcutItems").Width = 250; quick.UpdateLayout(); Invoke("RefreshShortcutColumns");
            Assert(grid.Columns == 1, "narrow shortcuts do not switch to one column");
            Control<ItemsControl>("ShortcutItems").Width = double.NaN;
            foreach (double density in new[] { .9, 1.0 })
            {
                quick.SetDensity(density);
                quick.UpdateLayout();
                side.Width = new GridLength(side.Width.Value - (frame.Width - 235) / density);
                frame.Width = 235;
                frame.Height = 300;
                quick.SetShortcutStatus("暂时无法读取文件", true, missing, true, retry: () => { });
                quick.UpdateLayout();
                Snapshot(quick, $"quick-tight-{(int)(100 * density)}.png", frame);
                foreach (var button in new[] { manage, layout, headerCollapse, repair, retry })
                {
                    var bounds = RelativeBounds(button, quick);
                    Assert(button.IsVisible && bounds.Width >= 43.5 && bounds.Height >= 43.5 &&
                        RelativeBounds(panel, quick).Contains(bounds),
                        $"clipped shortcut action at {density}: {button.Name} {bounds}, panel={RelativeBounds(panel, quick)}");
                }
            }
            Checks.Add("Shortcuts stay anchored through a slow retry at the bottom. Header and recovery targets remain available at all three densities.");
            quick.SetShortcutStatus("", true, null);
            quick.SetDensity(.8);
            quick.UpdateLayout();
            Click(quick, "LayoutButton");
            quick.UpdateLayout();
            Click(quick, "ManageShortcutsButton");
            Assert(managed == 0 && !manage.IsVisible && Control<Grid>("LayoutOptions").IsVisible,
                "a hidden management action interrupted layout settings");
            Click(quick, "LayoutBack");
            quick.UpdateLayout();
            Assert(manage.IsVisible && shortcutPage.IsVisible, "returning from layout lost the shortcut page");
            Click(quick, "ManageShortcutsButton");
            Assert(managed == 1 && !panel.IsVisible, "management did not hand off once");
            Click(quick, "RailTools"); quick.UpdateLayout();
            Reachable(quick, Control<Button>("StudyButton"));
            Control<Button>("ClassIslandButton").BringIntoView(); quick.UpdateLayout(); Reachable(quick, Control<Button>("ClassIslandButton"));
            Snapshot(quick, "quick-compact-tools.png");
            Checks.Add("Compact-density WPF rendering: first task and bottom tools reachable; shortcuts retain labels and switch between two/one columns; no Windows DPI change or hardware use");
        }
        finally
        {
            main.Close(); quick.Shutdown();
            string preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
            File.Delete(preference); File.Delete(preference + ".tmp");
        }
    }

    private static void CheckSidebarDrawWait(QuickAccessWindow quick)
    {
        int calls = 0;
        var flash = Button(quick, "RailSecRandom");
        var label = (TextBlock)quick.FindName("RailSecRandomLabel");
        var card = (FrameworkElement)quick.FindName("DrawReceiptCard");
        var draw = new TaskCompletionSource<SidebarDrawReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SidebarDrawReceipt> Draw() { calls++; return draw.Task; }
        quick.SetSecRandomQuickDrawAction(Draw, () => Task.CompletedTask);
        void Press() => quick.Dispatcher.Invoke(() => Click(quick, "RailSecRandom"));
        quick.UpdateLayout();
        var start = RelativeBounds(flash, quick);
        Press();
        Pause(430);
        Press();
        Assert(calls == 1 && label.Text == "闪抽" && flash.IsEnabled && !card.IsVisible, "short wait was announced or repeated");
        PumpUntil(() => label.Text == "处理中", "slow preflight did not show progress");
        quick.SetSecRandomQuickDrawAction(Draw, () => Task.CompletedTask);
        quick.UpdateLayout();
        Press();
        Assert(calls == 1 && !flash.IsEnabled && !card.IsVisible && start == RelativeBounds(flash, quick) &&
            System.Windows.Automation.AutomationProperties.GetName(flash) == "闪抽处理中",
            "slow draw moved the rail, allowed another command or lacked an accessible status");
        Snapshot(quick, "flash-wait.png", (Grid)quick.FindName("SidebarFrame"));
        draw.SetResult(new(SidebarDrawState.Succeeded, "模拟姓名"));
        PumpUntil(() => label.Text == "闪抽" && flash.IsEnabled, "completed draw did not revert");
        Press();
        Assert(calls == 1 && !card.IsVisible && Equals(flash.ToolTip, "闪抽一人"), "success leaked a name or lost its double tap guard");
        Pause(500);
        draw = new(TaskCreationOptions.RunContinuationsAsynchronously);
        draw.SetResult(new(SidebarDrawState.Failed, "未提交闪抽"));
        Press();
        Assert(calls == 2 && card.IsVisible && Button(quick, "DrawNext").IsVisible && label.Text == "闪抽",
            "failed preflight did not offer an explicit retry");
        draw = new(TaskCreationOptions.RunContinuationsAsynchronously);
        quick.Dispatcher.Invoke(() => Click(quick, "DrawNext"));
        PumpUntil(() => label.Text == "处理中", "manual retry never entered the waiting state");
        Assert(!card.IsVisible && calls == 3, "retry retained the previous error or submitted twice");
        quick.SetAutoHidden(true);
        draw.SetResult(new(SidebarDrawState.Pending, "请核实原请求", Guid.NewGuid()));
        PumpUntil(() => label.Text == "待核实", "missing receipt not retained");
        Assert(!quick.IsVisible && !card.IsVisible, "a delayed receipt reopened a protected display");
        quick.SetAutoHidden(false);
        Assert(!card.IsVisible, "returning from protected display opened the card");
        Press();
        Assert(calls == 3 && card.IsVisible && !Button(quick, "DrawNext").IsVisible, "pending receipt allowed another draw");
        Click(quick, "DrawReceiptDismiss");
        Checks.Add("Flash stays quiet for short waits, shows progress in place during a slow draw, suppresses repeat clicks and preserves pending verification across protected displays.");
    }

    private static UniformGrid FindQuickGrid(DependencyObject root)
    {
        if (root is UniformGrid grid) return grid;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            try { return FindQuickGrid(child); } catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException("shortcut grid not generated");
    }
}
