using System.Diagnostics;
using System.IO;
using System.Reflection;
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
    private static int RunQuickDirectHandleFocusFixture()
    {
        var app = new Application();
        return app.Run(new Window
        {
            Title = "NPEduTools.Test.quick-direct-handle-foreground",
            Width = 380,
            Height = 240,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new TextBlock
            {
                Text = "桌面侧栏测试窗口",
                FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
    }

    // Use an owned foreground window for native mouse and deterministic routed touch checks.
    private static void RunQuickDirectHandleChecks()
    {
        string executable = Environment.ProcessPath!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--quick-direct-handle-focus-fixture");
        using var fixture = Process.Start(start) ?? throw new InvalidOperationException("Could not start the owned foreground fixture.");
        try
        {
            PumpUntil(() =>
            {
                fixture.Refresh();
                return !fixture.HasExited && fixture.MainWindowHandle != 0;
            }, "the separate foreground fixture did not create a window");
            nint foreground = fixture.MainWindowHandle;
            GetWindowThreadProcessId(foreground, out uint owner);
            Assert(owner == fixture.Id, "the foreground target is not the owned fixture process");
            if (QuickForeground() != foreground) ActivateSlide(foreground);
            PumpUntil(() => QuickForeground() == foreground, "the separate foreground fixture did not take focus");
            VerifyDirectHandle(foreground);
        }
        finally
        {
            if (!fixture.HasExited)
            {
                fixture.CloseMainWindow();
                if (!fixture.WaitForExit(3000)) { fixture.Kill(); fixture.WaitForExit(3000); }
            }
        }
    }

    private static void VerifyDirectHandle(nint foreground)
    {
        string pipe = "NPEduTools.Test.quick-direct-handle." + Guid.NewGuid().ToString("N");
        QuickAccessWindow MakeRail() => new(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => { }, () => { });
        var quick = MakeRail();
        string preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath",
            BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(quick)!;
        var display = System.Windows.Forms.Screen.FromHandle(foreground).DeviceName;
        try
        {
            quick.Shutdown();
            Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
            File.WriteAllText(preference, JsonSerializer.Serialize(new { LeftSide = false, RelativeY = .55, Display = display, Compact = false }));
            quick = MakeRail();
            quick.SetDensity(.9);
            quick.ShowEntry();
            nint rail = new WindowInteropHelper(quick).Handle;
            var edge = Button(quick, "EdgeHandle");
            var panel = (FrameworkElement)quick.FindName("PanelSurface");
            var hint = (Border)quick.FindName("MoveHint");
            quick.UpdateLayout();
            Assert(QuickForeground() == foreground, "starting the collapsed rail stole focus");
            var scale = VisualTreeHelper.GetDpi(quick);
            int X(double dip) => (int)Math.Round(dip * scale.DpiScaleX);
            int Y(double dip) => (int)Math.Round(dip * scale.DpiScaleY);
            Point Top() => edge.PointToScreen(new Point());
            void AssertPlacement(Point start, int delta) =>
                Assert(Math.Abs(Top().X - start.X) <= 2 && Math.Abs(Top().Y - (start.Y + delta)) <= 2,
                    "the rail did not follow the original vertical delta without a jump");
            static CursorPoint Offset(CursorPoint point, int x, int y) => new() { X = point.X + x, Y = point.Y + y };
            bool Captured(bool touch) => touch ? edge.TouchesCaptured.Any() : edge.IsMouseCaptured;

            foreach (bool touch in new[] { false, true })
            {
                string device = touch ? "touch" : "mouse";
                quick.SetSide(touch);
                quick.SetCompact(touch);
                quick.UpdateLayout();
                var top = Top();
                string before = File.ReadAllText(preference);
                Gesture(touch, foreground, (_, _) => Assert(!panel.IsVisible, "pointer down opened the panel"));
                if (touch)
                    PumpUntil(() => Button(quick, "RailTools").IsVisible && !panel.IsVisible && QuickForeground() == foreground,
                        "touch tap did not reveal the passive toolbar");
                else
                    PumpUntil(() => panel.IsVisible && QuickForeground() == rail, "mouse tap did not open the panel");
                quick.UpdateLayout();
                AssertPlacement(top, 0);
                if (touch) Snapshot(quick, "quick-direct-compact-open.png");
                Gesture(touch, touch ? foreground : rail, (_, _) =>
                    Assert(touch ? Button(quick, "RailTools").IsVisible : panel.IsVisible, "pointer down closed the sidebar"));
                PumpUntil(() => !panel.IsVisible && (!touch || !Button(quick, "RailTools").IsVisible) && QuickForeground() == foreground,
                    device + " tap did not close and restore foreground");

                Gesture(touch, foreground, (startPoint, move) =>
                {
                    move(Offset(startPoint, X(quick.LeftSide ? 60 : -60), -Y(15)));
                    move(startPoint);
                });
                Assert(!panel.IsVisible && QuickForeground() == foreground && File.ReadAllText(preference) == before,
                    device + " horizontal slide and re-entry opened the panel, moved the rail or changed focus");
                AssertPlacement(top, 0);

                int collapsedDelta = Y(touch ? 38 : -38);
                Gesture(touch, foreground, (startPoint, move) =>
                {
                    move(Offset(startPoint, 0, Y(6)));
                    AssertPlacement(top, 0);
                    move(Offset(startPoint, 0, collapsedDelta));
                    AssertPlacement(top, collapsedDelta);
                    Assert(!panel.IsVisible && Captured(touch) && QuickForeground() == foreground &&
                        File.ReadAllText(preference) == before, "collapsed direct movement opened, saved early, lost capture or changed focus");
                });
                PumpUntil(() => File.ReadAllText(preference) != before, device + " direct drag did not save on release");
                AssertPlacement(top, collapsedDelta);
                Assert(!Captured(touch) && !panel.IsVisible && QuickForeground() == foreground, device + " drag release toggled or retained capture");

                top = Top();
                before = File.ReadAllText(preference);
                Gesture(touch, foreground, (_, _) => { });
                if (touch) Click(quick, "RailTools");
                PumpUntil(() => panel.IsVisible && QuickForeground() == rail, "could not reopen rail for direct movement");
                int firstDelta = Y(touch ? -31 : 31), finalDelta = Y(touch ? -52 : 52);
                Gesture(touch, rail, (startPoint, move) =>
                {
                    move(Offset(startPoint, 0, firstDelta));
                    AssertPlacement(top, firstDelta);
                    Assert(!panel.IsVisible && Captured(touch) && QuickForeground() == rail,
                        "expanded direct drag did not collapse in place with the original capture and foreground");
                    move(Offset(startPoint, 0, finalDelta));
                    AssertPlacement(top, finalDelta);
                    Assert(File.ReadAllText(preference) == before, "expanded direct drag saved before release");
                });
                PumpUntil(() => !Captured(touch) && !panel.IsVisible && QuickForeground() == foreground &&
                    File.ReadAllText(preference) != before, "expanded drag release did not save and restore the original window");
                AssertPlacement(top, finalDelta);
                Assert(quick.LeftSide == touch && Button(quick, "RailTools").IsVisible != touch, "direct drag changed side or rail shape");
                string input = touch ? "Routed WPF touch" : "Native mouse";
                Checks.Add($"{input}, {scale.PixelsPerInchX} DPI: tap, horizontal re-entry, collapsed drag and expanded same-capture drag passed.");
            }

            var saved = Top();
            string original = File.ReadAllText(preference);
            Gesture(true, foreground, (_, _) => { });
            Click(quick, "RailTools");
            PumpUntil(() => panel.IsVisible && QuickForeground() == rail, "could not reopen before forcing write failure");
            using (File.Open(preference, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Gesture(true, rail, (point, move) =>
                {
                    move(Offset(point, 0, Y(35)));
                    AssertPlacement(saved, Y(35));
                });
                PumpUntil(() => hint.IsVisible && QuickForeground() == foreground, "failed save did not explain the rollback and restore focus");
                AssertPlacement(saved, 0);
                Assert(File.ReadAllText(preference) == original && !panel.IsVisible && !Captured(true),
                    "failed save changed the previous placement or retained the touch");
                Snapshot(quick, "quick-direct-save-failed.png");
            }

            quick.Shutdown();
            quick = MakeRail();
            quick.SetDensity(.9);
            quick.ShowEntry();
            quick.UpdateLayout();
            var reopened = Button(quick, "EdgeHandle").PointToScreen(new Point());
            Assert((reopened - saved).Length <= 2 && QuickForeground() == foreground,
                "reopening the sidebar did not retain the last successfully saved position and original focus");
            Checks.Add("Write failure rolled back on screen and on disk, restored the external HWND, and reopened at the last saved position.");

            void Gesture(bool touch, nint expectedForeground, Action<CursorPoint, Action<CursorPoint>> whilePressed)
            {
                const uint down = 0x10006, move = 0x20006, up = 0x40000;
                var point = ScreenCenter(edge);
                PumpUntil(() => WindowFromPoint(point) == rail && QuickForeground() == expectedForeground,
                    "the owned rail or expected foreground did not settle before the gesture");
                Assert(GetCursorPos(out var cursor), "could not read the cursor position");
                var fixture = touch ? new FixtureTouch(901, quick, quick.PointFromScreen(new Point(point.X, point.Y))) : null;
                void DispatchTouch(uint state, CursorPoint at)
                {
                    fixture!.MoveTo(quick.PointFromScreen(new Point(at.X, at.Y)));
                    edge.RaiseEvent(new TouchEventArgs(fixture, Environment.TickCount)
                    {
                        RoutedEvent = state == down ? UIElement.PreviewTouchDownEvent :
                            state == up ? UIElement.PreviewTouchUpEvent : UIElement.PreviewTouchMoveEvent
                    });
                }
                if (touch) DispatchTouch(down, point);
                else
                {
                    Assert(SetCursorPos(point.X, point.Y) && WindowFromPoint(point) == rail, "could not target the owned rail");
                    SendMouseButton(2);
                }
                try
                {
                    PumpUntil(() => Captured(touch), "original pointer did not capture the rail");
                    whilePressed(point, next =>
                    {
                        if (touch) DispatchTouch(move, next);
                        else Assert(SetCursorPos(next.X, next.Y), "could not move the captured cursor");
                        point = next;
                        Pause(35);
                    });
                }
                finally
                {
                    Pause(28);
                    if (touch)
                    {
                        try { DispatchTouch(up, point); }
                        finally { fixture!.Stop(); }
                    }
                    else
                    {
                        SendMouseButton(4);
                        Pause(40);
                        if (GetCursorPos(out var current) && current.X == point.X && current.Y == point.Y)
                            SetCursorPos(cursor.X, cursor.Y);
                    }
                }
                Pause(70);
            }

            static void SendMouseButton(uint flags) =>
                Assert(SendInput(1, [new() { Mouse = new() { Flags = flags } }], Marshal.SizeOf<NativeInput>()) == 1,
                    "Windows did not deliver the native mouse button");
        }
        finally
        {
            quick.Shutdown();
            File.Delete(preference);
            File.Delete(preference + ".tmp");
        }
    }

    private static void TraceRailTouch(QuickAccessWindow quick, Button edge, nint rail)
    {
        HwndSource.FromHwnd(rail)?.AddHook((nint window, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message is 0x0245 or 0x0246 or 0x0247 or 0x024C)
                TraceTouch($"HWND {message:X} id={wParam.ToInt64() & 0xffff}");
            return 0;
        });
        void ObserveTouch(object? sender, TouchEventArgs args)
        {
            string position = "";
            if (PresentationSource.FromVisual(quick) is not null)
            {
                var touch = quick.PointToScreen(args.GetTouchPoint(quick).Position);
                var handle = edge.PointToScreen(new Point());
                position = $", touch=({touch.X:F1},{touch.Y:F1}), handle=({handle.X:F1},{handle.Y:F1})";
            }
            TraceTouch($"{args.RoutedEvent.Name}, id={args.TouchDevice.Id}, active={args.TouchDevice.IsActive}, " +
                $"captured={ReferenceEquals(args.TouchDevice.Captured, edge)}, foreground={QuickForeground():X}{position}");
        }
        foreach (var routed in new[] { UIElement.PreviewTouchDownEvent, UIElement.PreviewTouchMoveEvent,
                     UIElement.PreviewTouchUpEvent, UIElement.GotTouchCaptureEvent, UIElement.LostTouchCaptureEvent })
            quick.AddHandler(routed, new EventHandler<TouchEventArgs>(ObserveTouch), true);
        void ObserveStylus(object? sender, StylusEventArgs args) => TraceTouch($"{args.RoutedEvent.Name}, id={args.StylusDevice.Id}");
        quick.AddHandler(UIElement.PreviewStylusDownEvent, new StylusDownEventHandler(ObserveStylus), true);
        quick.AddHandler(UIElement.PreviewStylusMoveEvent, new StylusEventHandler(ObserveStylus), true);
        quick.AddHandler(UIElement.PreviewStylusUpEvent, new StylusEventHandler(ObserveStylus), true);
        quick.Deactivated += (_, _) => TraceTouch($"rail deactivated, foreground={QuickForeground():X}");
    }
}
