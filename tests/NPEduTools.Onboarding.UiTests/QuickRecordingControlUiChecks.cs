using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunQuickRecordingControlChecks(nint slide)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const uint down = 0x10006, move = 0x20006, up = 0x40000;
        bool nativeInput = slide != 0;
        string pipe = "NPEduTools.Test.quick-recording-controls." + Guid.NewGuid().ToString("N");
        var original = new RecorderControl("Automatic", Guid.NewGuid(), "period-one", 0, 1);
        var later = new RecorderControl("Manual", Guid.NewGuid(), "", 0, 1);
        var next = new RecorderControl("Manual", Guid.NewGuid(), "", 0, 1);
        var backend = new RecordingState("Recording", "第一场录课", Seconds: 31, Control: original);
        void Publish(RecordingState state) => Volatile.Write(ref backend, state);
        var automatic = new AutomaticRecordingState(true, Guid.NewGuid(), "自动计划照常", null, []);
        var calls = new ConcurrentQueue<RecorderCommand>();
        var allowFirstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0, queries = 0, unavailable = 0;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            if (request.Capability == "recording.status")
            {
                Interlocked.Increment(ref queries);
                if (Volatile.Read(ref unavailable) != 0) throw new IOException("fixture disconnected");
            }
            if (request.Recording is { } command)
            {
                calls.Enqueue(command);
                if (command.Action == "resume") Publish(Volatile.Read(ref backend) with { Phase = "Recording" });
                if (command.Action == "stop")
                {
                    if (Interlocked.Increment(ref stops) == 1)
                        await allowFirstStop.Task.WaitAsync(stop.Token);
                    else
                    {
                        Volatile.Write(ref unavailable, 1);
                        throw new IOException("stop result lost after acceptance");
                    }
                }
            }
            if (request.Automatic is { Action: not "lease" } && !(request.Capability == "recording.status" &&
                request.Automatic.Action is RecordingContract.ReadRestoreOptions or RecordingContract.ReadPlanStatus && Protocol.Validate(request) is null)) throw new InvalidOperationException("quick stop must not change the plan");
            return new(Protocol.Version, request.RequestId, "Succeeded", null, "", Recording: Volatile.Read(ref backend), Automatic: automatic);
        }, stop.Token));

        var main = IsolatedMainWindow(pipe);
        int pptActions = 0;
        var quick = new QuickAccessWindow(pipe, () => pptActions++, () => pptActions++, () => { }, () => { }, _ => { }, () => { }, () => { });
        var quickField = typeof(MainWindow).GetField("_quick", flags)!;
        var capture = typeof(QuickAccessWindow).GetField("_recordingPress", flags)!;
        string preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
        quickField.SetValue(main, quick);
        var priorContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        try
        {
            WorkspaceCall(main, "InitializeRecording");
            WorkspaceCall(main, "ConfigureQuickRecording");
            quick.SetSide(false);
            quick.SetDensity(.9);
            quick.Update(new TouchAssistState(true, false, false, "已开启"), "辅助已开启", true, "就绪", true);
            var pause = Button(quick, "RecordingPause");
            var stopButton = Button(quick, "RecordingStop");
            var confirm = Button(quick, "RecordingConfirmStop");
            var back = Button(quick, "RecordingCancelStop");
            var ppt = Button(quick, "PauseButton");
            var status = (TextBlock)quick.FindName("RecordingStatus");
            var handleStatus = (TextBlock)quick.FindName("HandleRecordingText");
            void VerifyHandle(string text) => Assert(handleStatus.IsVisible && handleStatus.Text == text,
                $"expected {text} on recording handle, got {handleStatus.Text} ({handleStatus.Visibility})");
            var prompt = (TextBlock)quick.FindName("RecordingConfirmationText");
            PumpUntil(() => status.Text.Contains("第一场录课"), "recording status did not reach the normal quick card");
            quick.ShowEntry();
            quick.UpdateLayout();
            VerifyHandle("录制中");
            var rail = new WindowInteropHelper(quick).Handle;
            if (nativeInput)
            {
                ClickFixturePoint(rail, quick.PointToScreen(QuickHandleCenter(quick)), slide,
                    () => PumpUntil(() => HasForeground(quick) && pause.IsVisible, "ordinary handle did not open the recording card"));
                Assert(InitializeTouchInjection(1, 3), "Windows touch injection unavailable: " + Marshal.GetLastWin32Error());
            }
            else
            {
                Click(quick, "EdgeHandle");
                quick.UpdateLayout();
                Assert(pause.IsVisible, $"ordinary handle did not open the recording card: panel={((Border)quick.FindName("PanelSurface")).IsVisible}, pause={pause.Visibility}, status={status.Text}");
            }
            Snapshot(quick, "01-recording-wide.png");
            if (!nativeInput)
            {
                foreach (var action in new[] { ppt, Button(quick, "PowerButton") })
                {
                    var origin = action.TranslatePoint(new Point(action.ActualWidth / 2, action.ActualHeight / 2), quick);
                    var finger = new FixtureTouch(329, quick, origin);
                    var resting = action.Background;
                    void Send(RoutedEvent route) => action.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = route });
                    try
                    {
                        Send(UIElement.PreviewTouchDownEvent);
                        Assert(action.IsPressed && action.Background != resting, "missing PPT press feedback on " + action.Name);
                        Snapshot(quick, "ppt-pressed-" + action.Name + ".png");
                        finger.MoveTo(origin - new Vector(0, action.ActualHeight));
                        Send(UIElement.PreviewTouchMoveEvent);
                        Assert(!action.IsPressed && action.Background == resting, "slide-out did not cancel PPT feedback");
                        finger.MoveTo(origin);
                        Send(UIElement.PreviewTouchMoveEvent);
                        Send(UIElement.PreviewTouchUpEvent);
                        Assert(pptActions == 0 && !action.IsPressed, "sliding back armed a PPT command");
                        Send(UIElement.PreviewTouchDownEvent);
                        quick.Update(new TouchAssistState(true, true, false, "已暂停"), "辅助已暂停", true, "就绪", true);
                        Send(UIElement.PreviewTouchUpEvent);
                        Assert(pptActions == 0 && !action.IsPressed && !action.TouchesCaptured.Any(),
                            "status change retained PPT feedback or submitted a stale command");
                        quick.Update(new TouchAssistState(true, false, false, "已开启"), "辅助已开启", true, "就绪", true);
                        Send(UIElement.PreviewTouchDownEvent);
                        Send(UIElement.PreviewTouchUpEvent);
                        Assert(pptActions == 1 && !action.IsPressed, "fresh PPT tap did not invoke exactly once");
                        pptActions = 0;
                    }
                    finally { finger.Stop(); }
                }
                Checks.Add("PPT pause and stop show a pressed state and cancel permanently on slide-out.");
            }

            quick.SetDensity(.8);
            if (!nativeInput)
            {
                // Cross the spacing threshold in both directions, including fractional DPI rounding.
                int[] heights = [300, 320, 325, 336, 340, 350, 450, 310];
                foreach (int height in heights)
                {
                    CapHeight(height);
                    CheckRail(height);
                    Assert(GeometryIsReachable(stopButton) && GeometryIsReachable(pause), $"clipped initial controls at {height} DIP");
                    var originalBounds = RelativeBounds(stopButton, quick);
                    var pptBefore = ppt.PointToScreen(new Point());
                    Tap(stopButton);
                    PumpUntil(() => confirm.IsVisible, "missing short-panel review");
                    Assert(!confirm.IsKeyboardFocused && (!quick.IsActive || back.IsKeyboardFocused) &&
                        GeometryIsReachable(confirm) && GeometryIsReachable(back) &&
                        RelativeBounds(back, quick) == originalBounds && !RelativeBounds(confirm, quick).IntersectsWith(originalBounds) &&
                        ppt.PointToScreen(new Point()) == pptBefore, $"short-panel review moved or clipped controls at {height} DIP");
                    if (height == 300) Snapshot(quick, "stop-review-300-dip.png");
                    Tap(back);
                    PumpUntil(() => stopButton.IsVisible, "short-panel cancel did not restore stop");
                    Assert(stops == 0, "a repeat tap submitted the short-panel review");
                }
                quick.Collapse(false);
                quick.UpdateStudy("学校自习进行中", "已收到最新采样", "", "查看学校自习", true);
                quick.OpenPanel();
                CapHeight(300);
                Snapshot(quick, "two-tasks-300.png");
                var power = Button(quick, "PowerButton");
                Assert(GeometryIsReachable(stopButton) && GeometryIsReachable(pause) &&
                    GeometryIsReachable(Button(quick, "StudyButton")) &&
                    Math.Abs(RelativeBounds(ppt, quick).Width - RelativeBounds(pause, quick).Width) < 1 &&
                    Math.Abs(RelativeBounds(power, quick).Left - RelativeBounds(stopButton, quick).Left) < 1,
                    "PPT and recording controls misaligned or clipped with both tasks active");
                Checks.Add("Study and recording remain actionable at 300 DIP with aligned PPT and recording controls");
                quick.UpdateStudy("自习状态待确认", "等待连接后台", "", "查看自习", false);
                foreach (bool left in new[] { true, false })
                {
                    quick.SetSide(left);
                    Click(quick, "EdgeHandle");
                    CapHeight(300);
                    CheckRail(300);
                    if (left) Snapshot(quick, "rail-left-300.png");
                    CapHeight(240);
                    CheckRailOverflow();
                }
                Checks.Add("Both rail sides fit all six targets at 300 DIP and keep the handle fixed when the tool list scrolls at 240 DIP");
                Checks.Add($"Recording and confirmation fit without moving PPT or shifting stop away from return at {string.Join(", ", heights)} DIP");
            }
            CapHeight();
            var pptPosition = ppt.PointToScreen(new Point());
            var stopBounds = RelativeBounds(stopButton, quick);
            var stopPoint = CenterOnPanel(stopButton);
            Tap(stopButton);
            PumpUntil(() => confirm.IsVisible, "first stop tap did not open the in-card confirmation");
            Assert(prompt.Text.Contains("只结束本场，后续安排不变") && GeometryIsReachable(confirm) && GeometryIsReachable(back) &&
                !RelativeBounds(confirm, quick).IntersectsWith(stopBounds) &&
                RelativeBounds(back, quick).Contains(stopBounds.Location) && ppt.PointToScreen(new Point()) == pptPosition,
                $"confirmation misplaced: stop={stopBounds}, confirm={RelativeBounds(confirm, quick)}, back={RelativeBounds(back, quick)}, " +
                $"viewport={quick.RenderSize}, PPT moved={ppt.PointToScreen(new Point()) != pptPosition}");
            Snapshot(quick, "02-stop-confirmation-short.png");
            if (nativeInput) TapAt(stopPoint);
            else Tap(back);
            PumpUntil(() => !confirm.IsVisible && stopButton.IsVisible, "a repeat tap on the old stop target did not return safely");
            Assert(stops == 0 && (!nativeInput || stopButton.IsKeyboardFocused),
                "the repeat tap issued a stop or left focus on the hidden confirmation");
            Checks.Add($"The original stop target and in-card confirm never overlap ({VisualTreeHelper.GetDpi(quick).PixelsPerInchX} DPI). The return action sends no stop.");

            var point = nativeInput ? Hold(pause) : default;
            if (!nativeInput)
            {
                RaiseKey(pause, Keyboard.PreviewKeyDownEvent);
                Assert(capture.GetValue(quick) is not null, "the WPF key did not latch the visible pause action");
            }
            try
            {
                Publish(Volatile.Read(ref backend) with { Phase = "Paused" });
                PumpUntil(() => Equals(pause.Content, "继续"), "fresh paused state did not reach the held button");
                VerifyHandle("已暂停");
            }
            finally
            {
                if (nativeInput) SendTouch(up, point);
                else RaiseKey(pause, Keyboard.PreviewKeyUpEvent);
            }
            Pause(68);
            Assert(calls.IsEmpty, "releasing the old Pause press sent Resume");

            if (nativeInput)
            {
                point = Hold(pause);
                try
                {
                    point.X += 112;
                    SendTouch(move, point);
                    Pause(32);
                }
                finally { SendTouch(up, point); }
                Pause(68);
                Assert(calls.IsEmpty, "sliding outside released a stale recording action");
            }
            Tap(pause);
            PumpUntil(() => calls.Count == 1 && Equals(pause.Content, "暂停") && pause.IsEnabled,
                "a fresh resume failed to change the original recording");
            Assert(calls.Single() is { Action: "resume", Control: { } resumed } && original.Matches(resumed),
                "resume targeted a different recording");

            Tap(stopButton);
            PumpUntil(() => confirm.IsVisible, "stop did not re-open confirmation");
            Publish(new("Recording", "第二场录课", Seconds: 11, Control: later));
            PumpUntil(() => !confirm.IsVisible && status.Text.Contains("第二场录课"), "the old confirmation survived a session rollover");
            Assert(stops == 0, "changing the session committed the old confirmation");
            Checks.Add(nativeInput
                ? "Native touch release cancels on phase reversal, outside motion and session rollover. A fresh Resume carries the exact original control."
                : "WPF key release cancels on phase reversal; session rollover dismisses confirmation. A fresh Resume carries the exact original control.");

            StartStop();
            PumpUntil(() => Volatile.Read(ref stops) == 1 && status.Text.Contains("正在请求停止"), "pending stop claimed save before the Host responded");
            Assert(!pause.IsEnabled && !stopButton.IsEnabled, "a second command can be issued while the original stop is outstanding");
            allowFirstStop.TrySetResult();
            int readBeforeSaving = Volatile.Read(ref queries);
            PumpUntil(() => Volatile.Read(ref queries) >= readBeforeSaving + 2,
                "the accepted stop did not continue observing the worker");
            Assert(status.Text.Contains("正在请求停止"), "acceptance was presented as saving before the worker reports it");
            VerifyHandle("停止中");
            Publish(Volatile.Read(ref backend) with { Phase = "Saving", Message = "正在写出" });
            PumpUntil(() => status.Text.Contains("正在保存本场"), "matching saving state was not shown");
            VerifyHandle("保存中");
            CapHeight();
            Snapshot(quick, "03-recording-saving-short.png");
            Publish(Volatile.Read(ref backend) with { Phase = "Saved", Message = "曾称已保存" });
            PumpUntil(() => status.Text.Contains("无法确认录课是否已停止"), "Saved without an output path was reported as a verified save");
            VerifyHandle("待核对");
            var verifiedOutput = Path.Combine(_output, "fixture-output.mp4");
            Publish(Volatile.Read(ref backend) with { OutputFile = verifiedOutput });
            PumpUntil(() => status.Text == "本场录课已保存", "verified completion for the bound session was not shown");
            VerifyHandle("已保存");

            Publish(new("Recording", "第三场录课", Seconds: 5, Control: next));
            PumpUntil(() => status.Text.Contains("第三场录课") && stopButton.IsEnabled, "new live recording did not win over the completed recording");
            int readBeforeLate = Volatile.Read(ref queries);
            Publish(new("Saved", "迟到的第二场回执", Control: later, OutputFile: verifiedOutput));
            PumpUntil(() => Volatile.Read(ref queries) >= readBeforeLate + 2, "late snapshots were not requested");
            Assert(status.Text.Contains("第三场录课") && stopButton.IsEnabled, "a late save receipt replaced the next recording");
            VerifyHandle("录制中");
            Publish(new("Recording", "第三场录课", Seconds: 7, Control: next));
            Checks.Add("Requesting, backend Saving, missing output and confirmed Saved were distinguished. Two stale reads could not replace the later live recording.");

            // The saved-to-live transition can reposition the overlay using the real desktop.
            // Reapply the simulated work area before computing native touch coordinates.
            CapHeight();
            Assert(GeometryIsReachable(stopButton), "stop is outside the short panel after a new recording");
            StartStop();
            PumpUntil(() => Volatile.Read(ref stops) == 2 && status.Text.Contains("无法确认录课是否已停止"), "a lost stop response did not show a result to verify");
            VerifyHandle("待核对");
            Assert(!pause.IsEnabled && !stopButton.IsEnabled, "disconnect enabled unsafe writes");
            quick.Collapse();
            if (nativeInput) PumpUntil(() => QuickForeground() == slide, "collapse did not return to PowerPoint");
            quick.OpenPanel();
            CapHeight();
            var taskStack = (Panel)quick.FindName("TaskStack");
            Assert(status.Text.Contains("无法确认录课是否已停止") && stops == 2 &&
                taskStack.Children[0] == quick.FindName("RecordingCard") &&
                Equals(status.Foreground, status.FindResource("TeacherWarningBrush")),
                "reopening replayed or obscured the original stop review");
            Snapshot(quick, "04-recording-unconfirmed-short.png");
            Publish(new("Saved", "原场次已经保存", Control: next, OutputFile: verifiedOutput));
            Volatile.Write(ref unavailable, 0);
            PumpUntil(() => status.Text == "本场录课已保存", "read-only reconciliation did not find the original recording");
            VerifyHandle("已保存");
            Assert(calls.Select(command => (command.Action, command.Control?.SessionId)).SequenceEqual(
                new[] { ("resume", (Guid?)original.SessionId), ("stop", (Guid?)later.SessionId), ("stop", (Guid?)next.SessionId) }),
                "a stop was duplicated or was routed to the wrong session");
            Checks.Add("Lost response survived close and reopen. A read-only reconnect confirmed the same session with exactly one command and no plan mutation.");

            void StartStop()
            {
                Tap(stopButton);
                PumpUntil(() => confirm.IsVisible, "ordinary stop did not offer confirmation");
                Tap(confirm);
            }

            void CheckRail(int height)
            {
                var railBounds = RelativeBounds((Border)quick.FindName("Rail"), quick);
                var viewport = RelativeBounds((ScrollViewer)quick.FindName("RailToolsViewport"), quick);
                var window = new Rect(quick.RenderSize);
                var handle = RelativeBounds(Button(quick, "EdgeHandle"), quick);
                File.AppendAllText(Path.Combine(_output, "rail-bounds.txt"),
                    $"height={height} left={quick.LeftSide} rail={railBounds} handle={handle} tools={viewport}\n");
                Assert(window.Contains(railBounds), $"rail clipped at {height} DIP: {railBounds} in {window}");
                foreach (string name in new[] { "EdgeHandle", "RailTools", "RailShortcuts", "RailSecRandom", "RailSettings", "RailFold" })
                {
                    var button = Button(quick, name);
                    var bounds = RelativeBounds(button, quick);
                    var visible = name == "EdgeHandle" ? railBounds : viewport;
                    visible.Inflate(.01, .01);
                    Assert(button.IsVisible && visible.Contains(bounds) && bounds.Height >= 43.99 && bounds.Width >= 43.99,
                        $"{name} at {height} DIP: {bounds} outside {visible} or too small");
                }
            }

            void CheckRailOverflow()
            {
                var viewport = (ScrollViewer)quick.FindName("RailToolsViewport");
                var edge = Button(quick, "EdgeHandle");
                var before = RelativeBounds(edge, quick);
                var fold = Button(quick, "RailFold");
                Assert(new Rect(quick.RenderSize).Contains(before) && viewport.ScrollableHeight > 0,
                    $"compact rail overflow clipped the handle or disabled scrolling: {before}");
                var tool = Button(quick, "RailShortcuts");
                var start = tool.TranslatePoint(new Point(tool.ActualWidth / 2, tool.ActualHeight / 2), quick);
                var finger = new FixtureTouch(310, quick, start);
                try
                {
                    void Send(RoutedEvent routed) => tool.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = routed });
                    Send(UIElement.PreviewTouchDownEvent);
                    finger.MoveTo(start - new Vector(0, 40));
                    Send(UIElement.PreviewTouchMoveEvent);
                    Send(UIElement.PreviewTouchUpEvent);
                    quick.UpdateLayout();
                    Assert(viewport.VerticalOffset > 0 && !tool.TouchesCaptured.Any() &&
                        ((ScrollViewer)quick.FindName("ToolsPage")).IsVisible && before == RelativeBounds(edge, quick),
                        "rail swipe switched pages, retained capture, failed to scroll, or moved the handle");
                }
                finally { finger.Stop(); }
                fold.BringIntoView();
                quick.UpdateLayout();
                var bounds = RelativeBounds(viewport, quick);
                bounds.Inflate(.01, .01);
                Assert(bounds.Contains(RelativeBounds(fold, quick)) && before == RelativeBounds(edge, quick),
                    "scrolling to the final tool displaced the handle or clipped the action");
                viewport.ScrollToTop();
                quick.UpdateLayout();
            }

            void CapHeight(int? logicalHeight = null)
            {
                // Let any queued DPI reposition and the panel's opening fade finish
                // before installing a temporary work-area constraint on the HWND.
                Pause(180);
                var area = System.Windows.Forms.Screen.FromHandle(rail).WorkingArea;
                Assert(ReadQuickTestRect(rail, out var native), "recording panel had no native bounds");
                int height = Math.Min(logicalHeight.HasValue
                    ? (int)Math.Round(logicalHeight.Value * VisualTreeHelper.GetDpi(quick).DpiScaleY)
                    : 600, area.Height);
                Assert(ResizeQuickTestWindow(rail, 0, native.Left, Math.Clamp(native.Top, area.Top, area.Bottom - height),
                    native.Right - native.Left, height, 0x14), "could not set the short office screen fixture");
                // The fixed overlay spans the desktop. Constrain its translated frame too,
                // so a short test HWND doesn't just clip the full-height desktop layout.
                var frame = (FrameworkElement)quick.FindName("SidebarFrame");
                ((TranslateTransform)frame.RenderTransform).Y = 0;
                frame.Height = height / VisualTreeHelper.GetDpi(quick).DpiScaleY;
                var panel = (FrameworkElement)quick.FindName("PanelSurface");
                PumpUntil(() =>
                {
                    quick.UpdateLayout();
                    return panel.IsVisible && ReadQuickTestRect(rail, out var capped) && capped.Bottom - capped.Top == height &&
                        Math.Abs(quick.ActualHeight * VisualTreeHelper.GetDpi(quick).DpiScaleY - height) <= 1;
                }, "the actual panel did not settle at the short work area height");
            }

            bool GeometryIsReachable(Button button)
            {
                var bounds = RelativeBounds(button, quick);
                var viewport = RelativeBounds((ScrollViewer)quick.FindName("ToolsPage"), quick);
                return button.IsVisible && bounds.Height >= 43.5 && viewport.Contains(bounds) && bounds.Bottom <= quick.ActualHeight &&
                    (!nativeInput || WindowFromPoint(ScreenCenter(button)) == rail);
            }

            CursorPoint CenterOnPanel(Button button)
            {
                Assert(button.IsVisible && button.IsEnabled, "touch target is unavailable: " + button.Name);
                return ScreenCenter(button);
            }

            CursorPoint Hold(Button button)
            {
                var target = CenterOnPanel(button);
                Assert(WindowFromPoint(target) == rail && HasForeground(quick), "touch would leave the fixture");
                SendTouch(down, target);
                try
                {
                    for (int frame = 0; frame < 12 && capture.GetValue(quick) is null; frame++)
                    {
                        Pause(22);
                        target.X += frame % 2 == 0 ? 8 : -8;
                        SendTouch(move, target);
                    }
                    PumpUntil(() => capture.GetValue(quick) is not null, "the WPF button did not capture the held touch");
                    return target;
                }
                catch { SendTouch(up, target); throw; }
            }

            void TapAt(CursorPoint target)
            {
                Assert(WindowFromPoint(target) == rail && HasForeground(quick), "touch would leave the fixture");
                SendTouch(down, target);
                try { Pause(47); }
                finally { SendTouch(up, target); }
                Pause(90);
            }

            void Tap(Button button)
            {
                if (nativeInput) TapAt(CenterOnPanel(button));
                else Click(quick, button.Name);
            }

            void RaiseKey(Button button, RoutedEvent keyEvent)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(button)!, 0, Key.Space) { RoutedEvent = keyEvent };
                button.RaiseEvent(args);
            }
        }
        finally
        {
            quickField.SetValue(main, null);
            main.Close();
            quick.Shutdown();
            SynchronizationContext.SetSynchronizationContext(priorContext);
            File.Delete(preference);
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
    }
}
