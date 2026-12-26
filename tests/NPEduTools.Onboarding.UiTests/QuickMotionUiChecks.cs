using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunQuickMotionChecks()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.quick-motion." + Guid.NewGuid().ToString("N");
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => { }, () => { }, canRestoreHiddenSidebar: true);
        var rail = (Border)quick.FindName("Rail");
        var panel = (Border)quick.FindName("PanelSurface");
        var content = (FrameworkElement)quick.Content;
        var handle = Button(quick, "EdgeHandle");
        bool motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        double firstOpacity = -1;
        panel.IsVisibleChanged += (_, _) => { if (panel.IsVisible) firstOpacity = panel.Opacity; };
        try
        {
            quick.SetCompact(true);
            quick.ShowEntry();
            quick.UpdateLayout();
            Point anchor = handle.PointToScreen(new Point());
            quick.OpenPanel();
            quick.UpdateLayout();
            Assert(panel.IsVisible && panel.IsHitTestVisible && (handle.PointToScreen(new Point()) - anchor).Length <= 2,
                "arrival changed the docked handle position or delayed panel controls");
            Assert(motion ? firstOpacity is >= .5 and < .7 : firstOpacity == 1, "first visible opacity violated the motion setting");
            double middle = -1;
            if (motion)
                PumpUntil(() => { middle = panel.Opacity; return middle > firstOpacity + .01 && middle < .995; },
                    "the panel did not render a middle opacity");
            PumpUntil(() => panel.Opacity == 1, "the open panel did not reach its final appearance");
            Checks.Add($"The first visible frame is {firstOpacity:F2}, intermediate is {middle:F2}, and active controls settle at the same dock anchor. System motion enabled: {motion}.");

            quick.Collapse(false);
            quick.OpenPanel();
            quick.Collapse(false);
            Assert(!panel.IsVisible && panel.Opacity == 1, "collapse left a panel or an unfinished fade");
            quick.OpenPanel();
            Assert(motion ? firstOpacity is >= .5 and < .7 : firstOpacity == 1, "rapid re-open reused the previous animation");
            quick.SetAutoHidden(true);
            Assert(!quick.IsVisible && panel.Visibility == Visibility.Collapsed && panel.Opacity == 1,
                "automatic avoidance left an animated ghost");
            quick.SetAutoHidden(false);
            Assert(quick.IsVisible && !panel.IsVisible, "recovery reopened an old panel animation");
            Checks.Add("Rapid reopen and immediate auto-avoidance clear the old animation without reviving the panel.");

            typeof(QuickAccessWindow).GetField("_handleActivity", flags)!.SetValue(quick, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency);
            typeof(QuickAccessWindow).GetMethod("RefreshHandleOpacity", flags)!.Invoke(quick, []);
            if (!SystemParameters.HighContrast)
            {
                if (motion)
                    PumpUntil(() => rail.Opacity is > .6 and < .99, "the rail had no intermediate idle opacity");
                PumpUntil(() => rail.Opacity == .6, "the compact rail did not settle at idle opacity");
            }
            else Assert(rail.Opacity == 1, "high contrast dimmed the compact rail");
            typeof(QuickAccessWindow).GetMethod("HandleActivity", flags)!.Invoke(quick, []);
            Assert(rail.Opacity == 1, "the handle stayed faint after input");
            Checks.Add("Idle dimming reaches its target and activity restores full opacity immediately.");

            quick.OpenPanel();
            SaveMotionFrame("sidebar-opening.png");
            PumpUntil(() => panel.Opacity == 1, "could not capture final panel frame");
            SaveMotionFrame("sidebar-open.png");
            quick.Collapse(false);
            SaveMotionFrame("sidebar-collapsed.png");
            RunQuickZOrderChecks(quick, handle);
        }
        finally
        {
            quick.Shutdown();
            var preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
            File.Delete(preference);
            File.Delete(preference + ".tmp");
        }

        void SaveMotionFrame(string name)
        {
            quick.UpdateLayout();
            int width = (int)Math.Ceiling(content.ActualWidth);
            int height = (int)Math.Ceiling(content.ActualHeight);
            var bounds = new Rect(0, 0, width, height);
            var frame = new DrawingVisual();
            using (var draw = frame.RenderOpen())
            {
                draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(40, 50, 55)), null, bounds);
                draw.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, bounds);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(_output, name));
            encoder.Save(stream);
        }
    }
}
