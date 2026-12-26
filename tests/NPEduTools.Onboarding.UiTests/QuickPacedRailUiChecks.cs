using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static void VerifyPacedNativeRail(nint slide, Action turnPageAfterSave, Action turnPageAfterRollback,
        Action? power = null, Action<QuickAccessWindow>? onOpen = null, Action? afterFirstClose = null,
        Action? turnPageWithTemporaryRail = null)
    {
        string pipe = "NPEduTools.Test.paced-rail." + Guid.NewGuid().ToString("N");
        string placement = Path.Combine(_output, pipe + ".json");
        string screen = System.Windows.Forms.Screen.FromHandle(slide).DeviceName;
        QuickAccessWindow CreateRail() => new(pipe, power ?? (() => { }), () => { }, () => { }, () => { }, _ => { }, () => { }, () => { },
            canRestoreHiddenSidebar: true, placementPath: placement);
        var quick = CreateRail();
        try
        {
            quick.Shutdown();
            File.WriteAllText(placement, JsonSerializer.Serialize(new { LeftSide = true, RelativeY = .55, Display = screen, Compact = true }));
            quick = CreateRail();
            quick.SetDensity(.9);
            quick.ShowEntry();
            quick.UpdateLayout();
            var hwnd = new WindowInteropHelper(quick).Handle;
            var edge = Button(quick, "EdgeHandle");
            var tools = Button(quick, "RailTools");
            var panel = (FrameworkElement)quick.FindName("PanelSurface");
            var hint = (FrameworkElement)quick.FindName("MoveHint");
            var dpi = VisualTreeHelper.GetDpi(quick);
            Assert(dpi.PixelsPerInchX == 144 && dpi.PixelsPerInchY == 144, "native rail acceptance requires actual 150% scaling");
            Assert(QuickForeground() == slide, "the collapsed handle took focus from the slide show");
            Assert(GetWindowRect(hwnd, out var captureBounds), "could not read the native rail bounds");
            var transparentPoint = new CursorPoint { X = ScreenCenter(edge).X, Y = captureBounds.Top + 10 };
            void CheckCaptureSurface()
            {
                Assert(GetWindowRect(hwnd, out var current) && current.Equals(captureBounds), "the rail moved or resized the capture window");
                Assert(GetAncestor(WindowFromPoint(transparentPoint), 2) == slide, "transparent rail space blocked the slideshow");
            }
            CheckCaptureSurface();
            TraceRailTouch(quick, edge, hwnd);
            Point Top() => edge.PointToScreen(new Point());
            CursorPoint Target()
            {
                var point = ScreenCenter(edge);
                Assert(edge.IsVisible && WindowFromPoint(point) == hwnd, "touch would leave the fixture handle");
                return point;
            }

            var samples = new List<(double Touch, double Rail, bool Captured, bool Expanded, bool Stable)>();
            edge.AddHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>((_, args) =>
            {
                double y = quick.PointToScreen(args.GetTouchPoint(quick).Position).Y;
                bool stable = GetWindowRect(hwnd, out var current) && current.Equals(captureBounds);
                samples.Add((y, Top().Y, ReferenceEquals(args.TouchDevice.Captured, edge), panel.IsVisible, stable));
            }), true);
            void CheckStroke(Point original, CursorPoint start, int travel)
            {
                var moved = samples.Where(s => Math.Abs(s.Touch - start.Y) >= 24).ToArray();
                Assert(moved.Length >= 3 && moved.All(s => s.Captured && !s.Expanded && s.Stable && Math.Abs(s.Rail - original.Y - (s.Touch - start.Y)) <= 2),
                    "native touch did not keep capture and follow the original screen-pixel delta");
                CheckCaptureSurface();
                Checks.Add($"At 144 DPI, {moved.Length} paced native move samples matched handle Y within 2 px (signed travel {travel} px).");
            }

            double firstOpacity = -1;
            var frames = new List<double>();
            panel.IsVisibleChanged += (_, _) => { if (panel.IsVisible) firstOpacity = panel.Opacity; };
            void RecordFrame(object? sender, EventArgs args)
            {
                if (panel.IsVisible && (frames.Count == 0 || frames[^1] != panel.Opacity)) frames.Add(panel.Opacity);
            }
            void WaitForOpen(string failure)
            {
                try { PumpUntil(() => panel.IsVisible && panel.Opacity == 1, failure); }
                catch (InvalidOperationException)
                {
                    Checks.Add($"Open did not settle: panel={panel.IsVisible}, first={firstOpacity:F2}, opacity={panel.Opacity:F2}, foreground={QuickForeground():X}, rail={hwnd:X}, slide={slide:X}.");
                    throw;
                }
                Assert(QuickForeground() == hwnd || QuickForeground() == slide, "opening moved foreground to an unrelated window");
            }
            void RevealRail()
            {
                SendPacedTouchStroke(Target(), 0, 4);
                PumpUntil(() => tools.IsVisible, "one paced native touch did not reveal the complete compact rail");
                quick.UpdateLayout();
                Assert(!panel.IsVisible && QuickForeground() == slide && !quick.IsActive, "the temporary rail opened details or took slide focus");
                CheckCaptureSurface();
            }
            void OpenTools()
            {
                TapControl(tools, slide);
            }
            void TapControl(Button button, nint foreground)
            {
                quick.UpdateLayout();
                PumpUntil(() => button.IsVisible && button.IsEnabled && button.ActualHeight > 0 &&
                    WindowFromPoint(ScreenCenter(button)) == hwnd && QuickForeground() == foreground,
                    "the native touch target did not settle: " + button.Name);
                SendPacedTouchStroke(ScreenCenter(button), 0, 4);
            }

            Point anchor = Top();
            RevealRail();
            Assert((Top() - anchor).Length <= 2, "opening the temporary rail moved the handle");
            Snapshot(quick, "native-touch-temporary-rail.png");
            CompositionTarget.Rendering += RecordFrame;
            try
            {
                OpenTools();
                WaitForOpen("a paced native touch on Classroom did not open and settle the sidebar");
            }
            finally { CompositionTarget.Rendering -= RecordFrame; }
            Assert((Top() - anchor).Length <= 2, "opening moved the handle");
            CheckCaptureSurface();
            bool motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
            Assert(motion ? firstOpacity is >= .5 and < .7 && frames.Any(o => o > firstOpacity + .01 && o < .995) : firstOpacity == 1,
                "native touch opening did not honor the motion setting");
            Checks.Add($"Real PowerPoint touch opening, 144 DPI: first={firstOpacity:F2}, frames={string.Join(", ", frames.Select(o => o.ToString("F2")))}, foreground={QuickForeground():X}.");
            Snapshot(quick, "native-touch-panel-open.png");
            onOpen?.Invoke(quick);

            var shortcutsPage = (FrameworkElement)quick.FindName("ShortcutsPage");
            var toolsPage = (FrameworkElement)quick.FindName("ToolsPage");
            var layout = (FrameworkElement)quick.FindName("LayoutOptions");
            TapControl(Button(quick, "RailShortcuts"), hwnd);
            PumpUntil(() => shortcutsPage.IsVisible && !toolsPage.IsVisible, "one native touch did not select Shortcuts");
            TapControl(Button(quick, "RailTools"), hwnd);
            PumpUntil(() => toolsPage.IsVisible && !shortcutsPage.IsVisible, "one native touch did not return to Classroom");
            TapControl(Button(quick, "LayoutButton"), hwnd);
            PumpUntil(() => layout.IsVisible && !toolsPage.IsVisible, "one native touch did not open Layout");
            TapControl(Button(quick, "LayoutBack"), hwnd);
            PumpUntil(() => !layout.IsVisible && toolsPage.IsVisible, "one native touch did not return from Layout");
            TapControl(Button(quick, "CollapseButton"), hwnd);
            PumpUntil(() => !panel.IsVisible && !tools.IsVisible && QuickForeground() == slide,
                "native touch close did not restore the collapsed handle and original slide show");
            quick.UpdateLayout();
            Assert(panel.Opacity == 1 && (Top() - anchor).Length <= 2, "native close left an animation or moved the anchor");
            Checks.Add("Native touch switched both pages from the rail, entered and exited Layout, and closed the panel with one touch per action. PowerPoint regained focus.");
            afterFirstClose?.Invoke();

            RevealRail();
            OpenTools();
            WaitForOpen("could not reopen before expanded native drag");
            string before = File.ReadAllText(placement);
            samples.Clear();
            var start = Target();
            const int upward = -78;
            SendPacedTouchStroke(start, upward, 13);
            PumpUntil(() => !panel.IsVisible && QuickForeground() == slide && File.ReadAllText(placement) != before,
                "native expanded drag did not restore PowerPoint and save on release");
            CheckStroke(anchor, start, upward);
            quick.UpdateLayout();
            var final = Top();
            var expected = anchor + new Vector(0, upward);
            Checks.Add($"Saved anchor: initial=({anchor.X:F1},{anchor.Y:F1}), expected=({expected.X:F1},{expected.Y:F1}), actual=({final.X:F1},{final.Y:F1}), " +
                $"last routed move=({samples[^1].Touch:F1},{samples[^1].Rail:F1}), persisted={File.ReadAllText(placement)}.");
            Assert((final - expected).Length <= 2, "saved position did not match the last touch frame");
            turnPageAfterSave();

            var saved = Top();
            var savedBytes = File.ReadAllText(placement);
            using (File.Open(placement, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                samples.Clear();
                start = Target();
                const int downward = 54;
                SendPacedTouchStroke(start, downward, 12);
                PumpUntil(() => hint.IsVisible && QuickForeground() == slide, "write failure did not return focus and report rollback");
                CheckStroke(saved, start, downward);
                Assert((Top() - saved).Length <= 2 && File.ReadAllText(placement) == savedBytes && !edge.TouchesCaptured.Any() &&
                    ((TextBlock)quick.FindName("MoveHintTitle")).Text == "位置未保存", "native failed save did not restore the previous position and file");
                turnPageAfterRollback();
                Snapshot(quick, "native-touch-save-failed.png");
            }
            Checks.Add("Native touch save failure restored the previous on-screen position, settings bytes, and foreground slide show.");
            if (turnPageWithTemporaryRail is not null)
            {
                RevealRail();
                turnPageWithTemporaryRail();
                Assert(tools.IsVisible && !panel.IsVisible, "a touch on a slide changed the passive toolbar");
                SendPacedTouchStroke(Target(), 0, 4);
                PumpUntil(() => !tools.IsVisible && QuickForeground() == slide, "the handle no longer folds the temporary rail");
                RevealRail();
                TapControl(Button(quick, "RailShortcuts"), slide);
                PumpUntil(() => shortcutsPage.IsVisible && tools.IsVisible && QuickForeground() == hwnd,
                    "one native touch on the expanded rail did not open Shortcuts");
                TapControl(Button(quick, "CollapseButton"), hwnd);
                PumpUntil(() => !panel.IsVisible && !tools.IsVisible && QuickForeground() == slide,
                    "closing Shortcuts did not restore the original slide");
                Checks.Add("The passive rail opened Shortcuts on its first touch. Closing the detail restored the original slide.");
            }
        }
        finally
        {
            quick.Shutdown();
            File.Delete(placement);
            File.Delete(placement + ".tmp");
        }
    }
}
