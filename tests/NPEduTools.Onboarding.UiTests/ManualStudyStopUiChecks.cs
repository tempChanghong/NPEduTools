using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendStudyMouseMessage(nint hwnd, uint message, nint buttons, nint coordinates);

    // Inject snapshots through the normal poll and count actual pipe requests, not just clicks.
    private sealed class ManualStopProbe
    {
        public volatile ManualStudyState? State;
        public volatile bool Offline;
        public readonly ConcurrentQueue<ManualStudyCommand> Commands = new();

        public HostResponse? Reply(HostRequest request, NoiseState snapshot)
        {
            if (State is not { } state) return null;
            if (request.Capability == "manual.study.status")
            {
                if (Offline) throw new System.IO.IOException("Disconnected during stop press");
                return new(1, request.RequestId, "Succeeded", null, "", ManualStudy: state);
            }
            if (request is not { Capability: "manual.study.command", ManualStudy: { } command }) return null;
            Commands.Enqueue(command);
            return new(1, request.RequestId, "Succeeded", null, "", ManualStudy: state, Noise: snapshot);
        }
    }

    private static void CheckManualStopPresses(MainWindow main, NoiseWindow panel, ManualStopProbe probe, Action<string> show)
    {
        var button = panel.StopButton;
        var field = typeof(NoiseWindow).GetField("_manual", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ManualStudyState? Seen() => (ManualStudyState?)field.GetValue(panel);
        var at = DateTimeOffset.UtcNow.AddMinutes(1);
        var reserved = new ManualStudyState(Guid.NewGuid(), 11, Guid.NewGuid(), "Preparing", null, at, at.AddHours(1), true, 600);
        var active = reserved with { Revision = 12, State = "Active" };
        var next = active with { Revision = 13, SessionId = Guid.NewGuid() };
        int clicks = 0, expected = 0;
        void Count(object sender, RoutedEventArgs args) => clicks++;
        void Publish(ManualStudyState state)
        {
            var prior = Seen();
            probe.State = state;
            PumpUntil(() => Seen() == state && !ReferenceEquals(prior, Seen()), $"no poll for {state.State} v{state.Revision}");
            main.UpdateLayout();
        }
        void KeyEvent(bool down, Key key = Key.Space)
        {
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(button)!, Environment.TickCount, key)
            { RoutedEvent = down ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent });
        }
        void Hold(Key key = Key.Space, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            Assert(button.Focus(), "stop action not focusable");
            KeyEvent(true, key);
            Assert(button.IsPressed, $"stop press did not begin at {line} ({key}, focus={button.IsKeyboardFocused})");
        }
        void Cancelled(string reason)
        {
            Assert(!button.IsPressed && clicks == expected && probe.Commands.IsEmpty, reason);
        }
        void Accepted(ManualStudyState state)
        {
            expected++;
            PumpUntil(() => !probe.Commands.IsEmpty && button.IsEnabled, "stop was not sent and acknowledged");
            Assert(clicks == expected && probe.Commands.TryDequeue(out var sent) &&
                sent == new ManualStudyCommand("end", state.InstanceId, state.Revision, state.SessionId) &&
                probe.Commands.IsEmpty, "stop sent twice or for a different target");
        }

        button.Click += Count;
        try
        {
            foreach (var (reason, expectedCause, otherCause) in new[]
            {
                ("ScheduledTakeover", "学校定时自习", "切换课堂模式"),
                ("ClassroomTransition", "切换课堂模式", "学校定时自习")
            })
            {
                Publish(reserved with { State = "Cancelled", Reason = reason });
                var status = (System.Windows.Controls.TextBlock)panel.FindName("ManualStatus");
                Assert(status.IsVisible && status.Text.Contains("预约开始时") && status.Text.Contains(expectedCause) &&
                    !status.Text.Contains(otherCause) && !status.Text.Contains(reason) &&
                    !button.IsVisible && !Button(panel, "ManualReportButton").IsVisible && probe.Commands.IsEmpty,
                    $"reservation conflict {reason} lost its cause or offered an action for a running session: {status.Text}");
            }
            Checks.Add("Manual reservation at start time: school priority and a classroom transition show distinct causes with no stop, report or command");
            Publish(reserved with { State = "Waiting" });
            Hold();
            Publish(reserved);
            Publish(reserved);
            Assert(button.IsPressed && button.Content.ToString() == "取消预约", "repeat poll changed the pending action");
            KeyEvent(false);
            Accepted(reserved);
            Hold();
            Snapshot(main, "manual-stop-held.png");
            Publish(active);
            Assert(!button.IsPressed && button.Content.ToString() == "结束手动自习", "start did not cancel held reservation action");
            Snapshot(main, "manual-stop-transition.png");
            KeyEvent(false);
            Cancelled("a held cancellation ended the newly started study");
            Hold();
            Publish(next);
            KeyEvent(false);
            Cancelled("a held end followed the replacement session");
            Checks.Add("Manual stop via Space: refresh A v11, start A v12, replacement B v13 sent 1/0/0 commands");

            Hold(Key.Enter);
            Publish(next with { Revision = 14 });
            Publish(next);
            KeyEvent(true, Key.Enter); // auto-repeat must not start a second gesture
            KeyEvent(false, Key.Enter);
            Cancelled("revision change and return revived a press");
            Hold();
            KeyEvent(false, Key.Enter);
            Assert(button.IsPressed, "unrelated key release completed the press");
            KeyEvent(true, Key.Escape);
            KeyEvent(false, Key.Escape);
            KeyEvent(false);
            Cancelled("Escape did not cancel the keyboard gesture");
            foreach (var changed in new[] { next with { InstanceId = Guid.NewGuid() }, next with { SessionId = Guid.NewGuid() },
                next with { State = "Preparing" }, next with { State = "Stopping" }, next with { State = "Ended" } })
            {
                Hold();
                Publish(changed);
                Assert(!button.IsPressed, $"held through {changed}");
                Publish(next);
                KeyEvent(false);
                Cancelled("restoring a former target revived a press");
            }
            Checks.Add("Manual stop independently checks instance, session, revision and action, including A to B to A");

            Hold();
            probe.Offline = true;
            PumpUntil(() => Seen() is null && !button.IsVisible, "stop stayed available offline");
            probe.Offline = false;
            Publish(next);
            KeyEvent(false);
            Cancelled("stop survived disconnect and reconnect");
            Hold();
            show("School");
            Assert(!button.IsVisible && !button.IsPressed, "hidden workspace kept the stop press");
            show("Manual");
            Publish(next);
            Assert(button.Focus(), "stop focus did not return");
            KeyEvent(false);
            Cancelled("stop survived navigation");
            Hold();
            Assert(((UIElement)Find(main, "StudyTab")).Focus(), "could not move focus off stop");
            Assert(button.Focus(), "could not refocus stop");
            KeyEvent(false);
            Cancelled("focus change revived a press");
            Hold(Key.Enter);
            KeyEvent(false, Key.Enter);
            Accepted(next);
            Checks.Add("Manual stop drops presses on disconnect, navigation and focus loss, then accepts a fresh Enter");

            var center = new Point(button.ActualWidth / 2, button.ActualHeight / 2);
            var finger = new FixtureTouch(259, main, center);
            void Touch(RoutedEvent route) =>
                button.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = route });
            try
            {
                Touch(UIElement.PreviewTouchDownEvent);
                Assert(button.IsPressed && finger.Captured == button, "stop did not capture touch");
                finger.MoveTo(new Point(-5, 10));
                Touch(UIElement.PreviewTouchMoveEvent);
                finger.MoveTo(center);
                Touch(UIElement.PreviewTouchUpEvent);
                Cancelled("sliding out and back ended the study");
                Touch(UIElement.PreviewTouchDownEvent);
                Assert(button.IsPressed, "second touch not captured");
                Publish(active);
                Assert(finger.Captured is null, "replacement did not release touch");
                Touch(UIElement.PreviewTouchUpEvent);
                Cancelled("touch followed a replacement study");
                Touch(UIElement.PreviewTouchDownEvent);
                Touch(UIElement.PreviewTouchUpEvent);
                Accepted(active);
            }
            finally { finger.Stop(); }
            Checks.Add("Manual stop releases touch on slide-out or replacement and accepts a fresh tap once");

            void Pointer(RoutedEvent route) => button.RaiseEvent(new MouseButtonEventArgs(
                Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = route });
            // Send the movement only to this fixture window. A routed MouseEventArgs
            // alone would reuse WPF's last pointer position, even after a cursor warp.
            var hwnd = new WindowInteropHelper(main).Handle;
            void Move(Point local, bool down)
            {
                var client = button.PointToScreen(local) - main.PointToScreen(new Point());
                int packed = ((int)client.Y << 16) | ((int)client.X & 0xffff);
                SendStudyMouseMessage(hwnd, 0x0200 /* WM_MOUSEMOVE */, down ? 1 : 0, packed);
            }
            Move(center, false);
            Pointer(UIElement.PreviewMouseDownEvent);
            Assert(button.IsPressed && button.IsMouseCaptured, "stop did not capture mouse");
            Move(new Point(center.X, -8), true);
            Assert(!button.IsPressed && !button.IsMouseCaptured, $"mouse exit kept stop pressed at {Mouse.GetPosition(button)}");
            Move(center, true);
            Pointer(UIElement.PreviewMouseUpEvent);
            Cancelled("mouse slide-out and return ended study");
            Pointer(UIElement.PreviewMouseDownEvent);
            Assert(button.IsPressed && button.IsMouseCaptured, "stop did not recapture mouse");
            Publish(next);
            Assert(!button.IsMouseCaptured, "replacement did not release mouse");
            Pointer(UIElement.PreviewMouseUpEvent);
            Cancelled("mouse release followed replacement");
            Pointer(UIElement.PreviewMouseDownEvent);
            Move(center, true);
            Assert(new Rect(button.RenderSize).Contains(Mouse.GetPosition(button)), "mouse not inside stop");
            Pointer(UIElement.PreviewMouseUpEvent);
            Accepted(next);
            Checks.Add("Manual stop cancels a stale mouse press and accepts a new click on the visible session once");
        }
        finally
        {
            button.Click -= Count;
            probe.State = null;
            probe.Offline = false;
        }
        PumpUntil(() => panel.StartButton.IsEnabled && Seen()?.State == "Cancelled", "stop probe left the fixture active");
        Cancelled("delayed stop request after returning to Host");
    }
}
