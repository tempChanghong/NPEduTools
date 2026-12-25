using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunWorkspaceFeedbackChecks()
    {
        var body = new StackPanel { Margin = new Thickness(20) };
        var owner = new Window { Width = 430, Height = 400, Content = body };
        var actions = new[] { ("TeacherButton", "取消"), ("TeacherPrimary", "保存设置"), ("TeacherDanger", "停止并保存") }
            .Select(pair => new Button { Style = (Style)owner.FindResource(pair.Item1),
                Content = pair.Item2, Margin = new Thickness(0, 0, 0, 8) }).ToList();
        foreach (var button in actions) body.Children.Add(button);
        var toggle = new CheckBox { Style = (Style)owner.FindResource("Switch"), Content = "启用提醒" };
        body.Children.Add(toggle);
        var details = new Expander { Header = "查看详情", Content = "本场已暂停",
            Style = (Style)owner.FindResource("SettingsDisclosure") };
        body.Children.Add(details);
        Exercise(owner, window =>
        {
            window.UpdateLayout();
            foreach (var button in actions)
            {
                button.Focus();
                var ring = (Border)button.Template.FindName("FocusRing", button);
                var face = (Border)button.Template.FindName("Face", button);
                Assert(button.IsKeyboardFocused && button.FocusVisualStyle == null && ring.IsVisible &&
                    !ring.IsHitTestVisible && ring.BorderBrush == button.Foreground &&
                    ((SolidColorBrush)face.BorderBrush).Color.A == 0 && button.ActualHeight >= 44,
                    "button must have one unobstructed focus outline, including after programmatic focus");
            }
            Snapshot(window, "workspace-focus.png");
            toggle.Focus();
            Assert(((Border)toggle.Template.FindName("SwitchFocus", toggle)).IsVisible && toggle.FocusVisualStyle == null &&
                actions.All(b => !((Border)b.Template.FindName("FocusRing", b)).IsVisible), "stale or missing focus ring");
            Checks.Add("Focus moves between normal, primary, destructive and switch controls without double borders.");
            details.IsExpanded = true;
            window.UpdateLayout();
            var panel = (StackPanel)details.Template.FindName("Body", details);
            Assert(panel.IsVisible && panel.IsHitTestVisible && WorkspaceMotion.GetReveal(panel), "disclosure delayed access to content");
            if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
                Assert(!panel.HasAnimatedProperties && panel.Opacity == 1, "a reduced motion disclosure animated");
            details.IsExpanded = false;
            Assert(!panel.IsVisible && panel.Opacity == 1, "collapse left an animation active");
            details.IsExpanded = true;
            PumpUntil(() => panel.IsVisible && panel.Opacity == 1, "reopened details remained dimmed");
            Checks.Add("Opening, immediately collapsing and reopening a disclosure keeps the content accessible.");
            try
            {
                NPEduTools.App.App.SetTeacherContrast(Application.Current.Resources, true);
                window.UpdateLayout();
                foreach (string role in new[] { "TeacherProgressBrush", "TeacherRecordingBrush", "TeacherScrollBrush", "TeacherErrorBrush" })
                    Assert(((SolidColorBrush)window.FindResource(role)).Color == SystemColors.WindowTextColor, role + " ignored high contrast");
                Assert(((SolidColorBrush)actions.Last().Foreground).Color == SystemColors.WindowTextColor,
                    "destructive confirmation did not switch to the system foreground");
                Snapshot(window, "workspace-contrast.png");
            }
            finally { NPEduTools.App.App.SetTeacherContrast(Application.Current.Resources, false); }
            Checks.Add("Recording, progress, scroll handles and destructive actions follow the active system palette.");
            window.Close();
        });
    }

    private static void RunDesktopDensityChecks()
    {
        CheckWorkspaceTypography();
        RunWorkspaceFeedbackChecks();
        RunButtonStateChecks();
        RunDesktopDensityRecoveryChecks();
        RunGeneralSettingsRowChecks();
        string pipe = "NPEduTools.Test.density." + Guid.NewGuid().ToString("N");
        var main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), BindingFlags.NonPublic | BindingFlags.Instance,
            null, [pipe, null, false], null)!;
        double scale = (double)typeof(MainWindow).Assembly.GetType("NPEduTools.App.DesktopDensity")!.GetMethod("Resolve")!.Invoke(null, [0d, 1280d, 680d, 1040d, 760d])!;
        Exercise(main, owner =>
        {
            // Simulate available WPF units at 2560x1440 / 200% without changing Windows DPI.
            ((FrameworkElement)owner.Content).LayoutTransform = new ScaleTransform(scale, scale);
            owner.Width = 1040 * scale; owner.Height = 760 * scale;
            owner.UpdateLayout();
            Assert(owner.Width <= 1248 && owner.Height <= 648, "main window overflows 2K/200% work area");
            Assert(((ComboBox)owner.FindName("DensityChoiceBox")).Items.Count == 4, "density controls missing");
            Assert(((FrameworkElement)owner.Content).ActualWidth >= 1030, "shrinking window also cramped logical content");
            Snapshot(owner, "main-2k-200-home.png");
            ((Button)owner.FindName("SettingsNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); owner.UpdateLayout();
            Snapshot(owner, "main-2k-200-settings.png");
            owner.Close();
        });
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => { }, () => { }, () => { });
        try
        {
            quick.Show(); quick.SetDensity(.8); quick.OpenPanel(); quick.UpdateLayout();
            var content = (FrameworkElement)quick.FindName("SidebarContent");
            Assert(content.LayoutTransform is ScaleTransform { ScaleX: > 0 and <= .8 }, "quick panel density not applied");
            Snapshot(quick, "quick-compact-expanded.png"); quick.Collapse(false); quick.UpdateLayout();
            Snapshot(quick, "quick-compact-rail.png");
        }
        finally { quick.Shutdown(); }
        Checks.Add("Real WPF home/settings at simulated 2K/200% available space; full/expanded rail scales consistently; no app startup, Host or sensors");
    }
}
