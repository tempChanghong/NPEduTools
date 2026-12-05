using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private const uint MixedMouseFrameTag = 0x4E504D58;

    [DllImport("user32.dll", EntryPoint = "GetMessageExtraInfo")]
    private static extern nint ReadMixedMessageExtraInfo();

    private static void VerifyMixedRailInput(nint slide, Func<int> currentPage, Action turnPage)
    {
        string pipe = "NPEduTools.Test.mixed-input." + Guid.NewGuid().ToString("N");
        string placement = Path.Combine(_output, pipe + ".json");
        string display = System.Windows.Forms.Screen.FromHandle(slide).DeviceName;
        File.WriteAllText(placement, JsonSerializer.Serialize(new { LeftSide = true, RelativeY = .55, Display = display, Compact = true }));
        string saved = File.ReadAllText(placement);
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => { }, () => { },
            canRestoreHiddenSidebar: true, placementPath: placement);
        Assert(GetCursorPos(out var originalCursor), "could not read the original cursor position");
        try
        {
            quick.SetDensity(.9);
            quick.ShowEntry();
            quick.UpdateLayout();
            var rail = new WindowInteropHelper(quick).Handle;
            var edge = Button(quick, "EdgeHandle");
            var tools = Button(quick, "RailTools");
            var panel = (FrameworkElement)quick.FindName("PanelSurface");
            var dpi = VisualTreeHelper.GetDpi(quick);
            Assert(dpi.PixelsPerInchX == 144 && dpi.PixelsPerInchY == 144, "mixed input acceptance requires actual 150% scaling");
            Assert(!tools.IsVisible && !panel.IsVisible && QuickForeground() == slide, "the compact rail did not start passive");
            Assert(GetWindowRect(rail, out var originalBounds), "could not read the native rail bounds");

            var point = ScreenCenter(edge);
            PumpUntil(() => edge.IsVisible && WindowFromPoint(point) == rail, "the compact handle did not settle as a native target");
            Assert(SetCursorPos(point.X, point.Y), "could not align the cursor with the stationary touch target");
            Pause(90);
            int transitions = 0, touchDowns = 0, touchUps = 0, mouseDowns = 0, mouseUps = 0;
            long touchUpAt = 0;
            double largestGap = 0;
            var crossTargetFailures = new List<string>();
            var source = HwndSource.FromHwnd(rail) ?? throw new InvalidOperationException("the mixed input fixture has no HWND source");
            tools.IsVisibleChanged += (_, _) =>
            {
                transitions++;
                TraceTouch($"rail visibility {tools.IsVisible}, transition {transitions}, foreground {QuickForeground():X}");
            };
            edge.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>((_, _) => touchDowns++), true);
            edge.AddHandler(UIElement.PreviewTouchUpEvent, new EventHandler<TouchEventArgs>((_, _) =>
            {
                touchUps++;
                touchUpAt = Stopwatch.GetTimestamp();
            }), true);
            var mouse = new MouseButtonEventHandler((_, e) =>
                TraceTouch($"WPF {e.RoutedEvent.Name} source={e.OriginalSource?.GetType().Name}, stylus={e.StylusDevice?.TabletDevice.Type}, handled={e.Handled}"));
            quick.AddHandler(Mouse.PreviewMouseDownEvent, mouse, true);
            quick.AddHandler(Mouse.PreviewMouseUpEvent, mouse, true);
            TraceRailTouch(quick, edge, rail);
            ComponentDispatcher.ThreadFilterMessage += ObserveQueuedMouse;
            source.AddHook(ObserveHwndMouse);
            try
            {
                for (int i = 0; i != 4; i++)
                {
                    TouchHandle(open: true);
                    MouseHandle(open: false, afterTouch: true);
                    MouseHandle(open: true, afterTouch: false);
                    TouchHandle(open: false);
                    MouseHandle(open: true, afterTouch: true);
                    TouchHandle(open: false);
                }
                Pause(250); // Detect a late touch promotion or repeated action after the last press.
                CheckPassive(open: false, expectedTransitions: 24);
                Checks.Add($"24 alternating native inputs in place caused exactly 24 visibility changes. Eight mouse presses began within {largestGap:F1} ms of TouchUp with no cursor move.");

                CheckMouseWhileFingerHeld();
                CheckMouseReleasedOutside();
                var toolPoint = WaitForNativeButton(tools);
                SendPacedTouchStroke(toolPoint, 0, 4);
                PumpUntil(() => panel.IsVisible && HasForeground(quick), "a native touch did not open the classroom panel");
                var close = Button(quick, "CollapseButton");
                var closePoint = WaitForNativeButton(close);
                CheckCrossTargetClose("cursor warp", () => ClickFixturePoint(rail, new Point(closePoint.X, closePoint.Y), rail,
                    () => PumpUntil(() => !panel.IsVisible && QuickForeground() == slide, "a native mouse click did not close the classroom panel")), close);
                CheckPassive(open: false, expectedTransitions: 26);

                Assert(SetCursorPos(point.X, point.Y), "could not return the cursor to the collapsed handle");
                MouseHandle(open: true, afterTouch: false);
                toolPoint = WaitForNativeButton(tools);
                ClickFixturePoint(rail, new Point(toolPoint.X, toolPoint.Y), slide,
                    () => PumpUntil(() => panel.IsVisible && HasForeground(quick), "a native mouse click did not reopen the classroom panel"));
                Assert(File.ReadAllText(placement) == saved, "alternating input changed the saved sidebar placement or mode");

                string draggedPlacement = DragFromPanel();
                MouseHandle(open: true, afterTouch: true);
                Assert(File.ReadAllText(placement) == draggedPlacement, "the immediate mouse click changed the dragged position");
                Checks.Add("Touch dragged the expanded sidebar and saved its new position. A mouse click at the exact release pixel reopened the passive rail without moving the cursor or stealing PowerPoint focus.");
                SendPacedTouchStroke(WaitForNativeButton(tools), 0, 4);
                PumpUntil(() => panel.IsVisible && HasForeground(quick), "a native touch did not reopen the classroom panel after the drag");
                closePoint = WaitForNativeButton(close);
                Assert(QuickForeground() == rail, "the reopened classroom panel lost focus");
                CheckCrossTargetClose("native mouse move", () =>
                {
                    MoveFixtureMouse(closePoint);
                    PumpUntil(() => GetCursorPos(out var cursor) && cursor.X == closePoint.X && cursor.Y == closePoint.Y && WindowFromPoint(cursor) == rail,
                        "the injected mouse movement did not reach the close button's screen coordinates");
                    Checks.Add($"First click after native MOVE to ({closePoint.X},{closePoint.Y}); WPF reports over={ControlName(Mouse.DirectlyOver)}.");
                    ClickStationary();
                    PumpUntil(() => !panel.IsVisible && QuickForeground() == slide, "a native click after mouse movement did not close the reopened panel");
                }, close);
                CheckPassive(open: false, expectedTransitions: 30);
                Assert(File.ReadAllText(placement) == draggedPlacement, "closing the reopened panel changed the dragged position");
                turnPage();
                Assert(crossTargetFailures.Count == 0, string.Join(Environment.NewLine, crossTargetFailures));
            }
            finally
            {
                ComponentDispatcher.ThreadFilterMessage -= ObserveQueuedMouse;
                source.RemoveHook(ObserveHwndMouse);
            }

            void ObserveQueuedMouse(ref MSG message, ref bool handled)
            {
                if (message.hwnd != rail || message.message is not (0x200 or 0x201 or 0x202 or 0x203)) return;
                uint extra = unchecked((uint)ReadMixedMessageExtraInfo().ToInt64());
                if (message.message == 0x200 && extra != MixedMouseFrameTag) return;
                if (extra == MixedMouseFrameTag)
                {
                    if (message.message == 0x202) mouseUps++;
                    else if (message.message is 0x201 or 0x203) mouseDowns++;
                }
                TraceTouch($"queued HWND={rail:X} mouse={message.message:X} extra={extra:X8} foreground={QuickForeground():X}");
            }

            nint ObserveHwndMouse(nint hwnd, int message, nint wp, nint lp, ref bool handled)
            {
                if (message is 0x21 or 0x201 or 0x202 or 0x203 or 0x215)
                {
                    nint extra = ReadMixedMessageExtraInfo();
                    var stylus = Stylus.CurrentStylusDevice;
                    TraceTouch($"HWND={hwnd:X} mouse={message:X} extra={extra:X} foreground={QuickForeground():X} stylusInRange={stylus?.InRange} stylusInAir={stylus?.InAir} over={ControlName(Mouse.DirectlyOver)} capture={ControlName(Mouse.Captured)}");
                }
                return 0;
            }

            void TouchHandle(bool open)
            {
                int before = transitions, downs = touchDowns, ups = touchUps;
                CheckStationaryTarget();
                SendPacedTouchStroke(point, 0, 4);
                if (transitions == before) PumpUntil(() => transitions > before, "the native touch did not toggle the compact rail");
                Assert(touchDowns == downs + 1 && touchUps == ups + 1, "the compact handle did not receive exactly one WPF touch contact");
                CheckPassive(open, before + 1);
            }

            void MouseHandle(bool open, bool afterTouch)
            {
                int before = transitions;
                CheckStationaryTarget();
                double delay = afterTouch ? Stopwatch.GetElapsedTime(touchUpAt).TotalMilliseconds : 0;
                if (afterTouch)
                {
                    largestGap = Math.Max(largestGap, delay);
                    Assert(delay <= 100, $"the fixture mouse press missed the immediate handoff window ({delay:F1} ms)");
                }
                TraceTouch($"stationary mouse press ({point.X},{point.Y}) expected open={open}, after TouchUp={delay:F1} ms, immediate={afterTouch}, no cursor move");
                ClickStationary();
                if (transitions == before) PumpUntil(() => transitions > before, "the stationary native mouse click did not toggle the rail");
                CheckPassive(open, before + 1);
            }

            void CheckMouseWhileFingerHeld()
            {
                int before = transitions, ups = touchUps;
                CheckStationaryTarget();
                SendPacedTouchFrame(0x10006, point);
                try
                {
                    SendPacedTouchFrame(0x20006, point);
                    PumpUntil(() => edge.TouchesCaptured.Any(), "the stationary finger did not acquire capture");
                    ClickStationary();
                    Assert(edge.TouchesCaptured.Any() && touchUps == ups, "the genuine mouse click cancelled the active finger");
                    CheckPassive(open: false, before);
                }
                finally { SendPacedTouchFrame(0x40000, point); }
                PumpUntil(() => transitions > before, "the held finger could not toggle the rail after mouse input");
                Assert(touchUps == ups + 1, "the held finger did not route exactly one touch release");
                CheckPassive(open: true, before + 1);
                Checks.Add("One stationary mouse click while the finger held capture neither toggled the rail nor disturbed the finger. TouchUp opened it once.");
            }

            void CheckMouseReleasedOutside()
            {
                var tool = WaitForNativeButton(tools);
                var screen = System.Windows.Forms.Screen.FromHandle(slide).Bounds;
                var outside = new CursorPoint { X = screen.Left + screen.Width / 2, Y = tool.Y };
                Assert(GetAncestor(WindowFromPoint(outside), 2) == slide && SetCursorPos(tool.X, tool.Y),
                    "could not set up a mouse release outside the passive rail");
                int downs = mouseDowns;
                MouseFrame(2);
                try
                {
                    PumpUntil(() => mouseDowns == downs + 1, "the mouse press did not reach the rail before leaving it");
                    MoveFixtureMouse(outside);
                    PumpUntil(() => GetCursorPos(out var cursor) && cursor.X == outside.X && cursor.Y == outside.Y,
                        "the mouse did not leave the passive rail");
                }
                finally { MouseFrame(4); }
                Pause(120);
                CheckPassive(open: true, expectedTransitions: 25);
                Checks.Add("Releasing a mouse press outside the passive rail did not open a panel or turn a PowerPoint page. The next native touch must still open the classroom panel.");
            }

            string DragFromPanel()
            {
                const int travel = -54;
                int ups = touchUps;
                var start = WaitForNativeButton(edge);
                point = new CursorPoint { X = start.X, Y = start.Y + travel };
                Assert(SetCursorPos(point.X, point.Y), "could not position the cursor at the future release pixel before dragging");
                SendPacedTouchStroke(start, travel, 8);
                if (QuickForeground() != slide || touchUps != ups + 1)
                    PumpUntil(() => QuickForeground() == slide && touchUps == ups + 1, "the native drag did not finish and return focus to PowerPoint");
                CheckStationaryTarget();
                CheckPassive(open: false, expectedTransitions: 28);
                var dragged = File.ReadAllText(placement);
                Assert(dragged != saved, "the native drag did not save its new position");
                return dragged;
            }

            CursorPoint WaitForNativeButton(Button button)
            {
                PumpUntil(() => button.IsVisible && button.ActualHeight > 0 && WindowFromPoint(ScreenCenter(button)) == rail,
                    "native sidebar target did not settle: " + button.Name);
                return ScreenCenter(button);
            }

            void CheckCrossTargetClose(string movement, Action click, Button close)
            {
                try { click(); }
                catch (InvalidOperationException error)
                {
                    // Keep the mouse failure, but close by touch so the independent drag and movement checks can still run.
                    crossTargetFailures.Add($"{movement}: {error.Message}");
                    Checks.Add(crossTargetFailures[^1]);
                    SendPacedTouchStroke(WaitForNativeButton(close), 0, 4);
                    PumpUntil(() => !panel.IsVisible && QuickForeground() == slide, "the diagnostic recovery touch did not close the panel");
                }
            }

            void ClickStationary()
            {
                int downs = mouseDowns, ups = mouseUps;
                MouseFrame(2);
                try { Pause(25); }
                finally { MouseFrame(4); }
                PumpUntil(() => mouseDowns > downs && mouseUps > ups, "native mouse frames did not reach the sidebar HWND queue");
                Assert(mouseDowns == downs + 1 && mouseUps == ups + 1, "the rail received duplicate native mouse frames");
            }

            void CheckStationaryTarget()
            {
                quick.UpdateLayout();
                var center = ScreenCenter(edge);
                Assert(GetCursorPos(out var cursor) && cursor.X == point.X && cursor.Y == point.Y &&
                    Math.Abs(center.X - point.X) <= 2 && Math.Abs(center.Y - point.Y) <= 2 &&
                    WindowFromPoint(point) == rail && QuickForeground() == slide,
                    $"the cursor ({cursor.X},{cursor.Y}), center ({center.X},{center.Y}) or foreground changed during the handoff at ({point.X},{point.Y})");
            }

            void CheckPassive(bool open, int expectedTransitions)
            {
                Assert(transitions == expectedTransitions && tools.IsVisible == open && !panel.IsVisible && !quick.IsActive &&
                    QuickForeground() == slide && currentPage() == 2 && GetWindowRect(rail, out var bounds) && bounds.Equals(originalBounds),
                    $"input toggled the passive rail incorrectly: expected open={open}, actual={tools.IsVisible}, transitions={transitions}/{expectedTransitions}, foreground={QuickForeground():X}/{slide:X}");
            }
        }
        finally
        {
            quick.Shutdown();
            SetCursorPos(originalCursor.X, originalCursor.Y);
            File.Delete(placement);
        }

        static void MouseFrame(uint flags) =>
            Assert(SendInput(1, [new() { Mouse = new() { Flags = flags, Extra = MixedMouseFrameTag } }], Marshal.SizeOf<NativeInput>()) == 1,
                $"Windows rejected the stationary mouse frame {flags:X}");

        static void MoveFixtureMouse(CursorPoint point)
        {
            const uint move = 0x0001, noCoalesce = 0x2000, virtualDesk = 0x4000, absolute = 0x8000;
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            Assert(SendInput(1, [new() { Mouse = new()
            {
                X = ToAbsolute(point.X - desktop.Left, desktop.Width),
                Y = ToAbsolute(point.Y - desktop.Top, desktop.Height),
                Flags = move | noCoalesce | virtualDesk | absolute,
                Extra = MixedMouseFrameTag
            } }], Marshal.SizeOf<NativeInput>()) == 1, "Windows rejected the native mouse movement");

            static int ToAbsolute(int offset, int length) => (int)(((long)offset * 65536 + 32768) / length);
        }

        static string? ControlName(IInputElement? element)
        {
            var visual = element as Visual;
            while (visual is not null)
            {
                if (visual is Button button) return button.Name;
                visual = VisualTreeHelper.GetParent(visual) as Visual;
            }
            return element?.GetType().Name;
        }
    }
}
