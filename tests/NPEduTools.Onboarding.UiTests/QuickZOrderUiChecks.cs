using System.Windows;
using System.Windows.Interop;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunQuickZOrderChecks(QuickAccessWindow quick, FrameworkElement edge)
    {
        const uint noActivate = 0x10, keepBounds = 0x03;
        const int topmost = 0x8, passive = 0x08000000;
        var rail = new WindowInteropHelper(quick).Handle;
        var cover = new Window
        {
            Title = "Test presentation", Width = 160, Height = 160, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false
        };
        var point = ScreenCenter(edge);
        try
        {
            cover.Show();
            var other = new WindowInteropHelper(cover).Handle;
            Assert(SetWindowPos(other, -1, point.X - 80, point.Y - 80, 160, 160, noActivate) &&
                WindowFromPoint(point) == other, "fixture did not occlude the idle handle");
            var foreground = QuickForeground();
            PumpUntil(() => WindowFromPoint(point) == rail, "another topmost window buried the handle", 2.5);
            Assert(QuickForeground() == foreground, "passive recovery took foreground");
            Checks.Add("Recovered the handle under a non-activating topmost cover without a foreground change.");

            Assert(SetWindowPos(rail, -2, 0, 0, 0, 0, noActivate | keepBounds) &&
                (QuickWindowStyle(rail, -20) & topmost) == 0, "fixture could not demote the rail");
            cover.Activate();
            PumpUntil(() => HasForeground(cover) && WindowFromPoint(point) == rail,
                "foreground switch failed to restore the demoted handle or stole focus", 2.5);
            Assert((QuickWindowStyle(rail, -20) & (topmost | passive)) == (topmost | passive) &&
                ScreenCenter(edge).Equals(point), "recovery moved or activated the handle");
            Checks.Add("Restored native topmost and kept the anchor, NOACTIVATE and presentation focus.");

            var grip = edge.PointToScreen(new Point(edge.ActualWidth * .25, edge.ActualHeight * .25));
            var corner = new CursorPoint { X = (int)Math.Round(grip.X), Y = (int)Math.Round(grip.Y) };
            Assert(SetWindowPos(other, -1, point.X - 80, point.Y - 160, 160, 160, noActivate) &&
                WindowFromPoint(point) == rail && WindowFromPoint(corner) == other, "fixture failed to partly cover the grip");
            PumpUntil(() => WindowFromPoint(corner) == rail && HasForeground(cover), "partly covered grip remained buried", 2.5);
            Checks.Add("Partial coverage of the drag area is detected even with an unobstructed handle center.");

            quick.OpenPanel();
            PumpUntil(() => HasForeground(quick), "panel did not activate on explicit open");
            var openPoint = ScreenCenter(edge);
            Assert(SetWindowPos(other, -1, openPoint.X - 80, openPoint.Y - 80, 160, 160, noActivate),
                "could not place a passive cover over the expanded panel");
            Pause(1200);
            Assert(HasForeground(quick) && WindowFromPoint(openPoint) == other, "idle recovery reordered an expanded panel");
            quick.Collapse(false);
            cover.Activate();
            Checks.Add("Explicit open retains normal panel activation and suspends the passive handle check.");

            quick.SetAutoHidden(true);
            Pause(1200);
            Assert(!quick.IsVisible && WindowFromPoint(point) == other, "auto-avoidance was overridden");
            quick.SetAutoHidden(false);
            PumpUntil(() => WindowFromPoint(point) == rail, "handle failed to return after avoidance");
            Assert(quick.SetManuallyHidden(true), "could not hide the handle");
            Pause(1200);
            Assert(!quick.IsVisible && WindowFromPoint(point) == other, "manual hiding was overridden");
            Assert(quick.SetManuallyHidden(false), "could not restore the handle");
            PumpUntil(() => WindowFromPoint(point) == rail && HasForeground(cover), "manual restore lost visibility or focus");
            Checks.Add("Manual hiding and automatic avoidance both outlast the idle check and restore without activation.");
        }
        finally { cover.Close(); }
    }
}
