using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static void CheckClassroomTarget(Visual root, FrameworkElement target)
    {
        var bounds = RelativeBounds(target, root);
        Assert(bounds.Width >= 43.99 && bounds.Height >= 43.99,
            $"{target.Name} touch bounds: {bounds}, DPI scale {VisualTreeHelper.GetDpi(target).DpiScaleX}");
    }

    private static void CheckClassroomHits(Window main, Button button, Rect? original = null)
    {
        CheckClassroomTarget(main, button);
        var bounds = original ?? RelativeBounds(button, main);
        foreach (double x in new[] { bounds.Left + 2, bounds.Left + bounds.Width / 2, bounds.Right - 2 })
        {
            var hit = main.InputHitTest(new Point(x, bounds.Top + bounds.Height / 2));
            Assert(button.IsEnabled && hit is DependencyObject visual && (button == visual || button.IsAncestorOf(visual)),
                $"{button.Name} missed at {x} in {bounds}: {hit}");
        }
        Assert(!string.IsNullOrWhiteSpace(new ButtonAutomationPeer(button).GetName()), $"{button.Name} missing accessible name");
    }

    private static Button CheckCalendarTarget(Visual root, DatePicker date)
    {
        var icon = (Button)date.Template.FindName("PART_Button", date);
        var editor = (TextBox)date.Template.FindName("PART_TextBox", date);
        Assert(VisualTreeHelper.GetDpi(icon).DpiScaleX == VisualTreeHelper.GetDpi(root).DpiScaleX,
            "calendar template at wrong DPI");
        CheckClassroomTarget(root, icon);
        Assert(RelativeBounds(editor, root).Right <= RelativeBounds(icon, root).Left + .01 &&
            editor.ExtentWidth <= editor.ViewportWidth + 1, $"{date.Name} calendar obscures the date: {editor.Text}");
        return icon;
    }

    private static void CheckSchoolDays(MainWindow main, AutoRecordingWindow plan)
    {
        Button[] days = [plan.TodayButton, plan.TomorrowButton, plan.AfterTomorrowButton];
        foreach (var day in days) CheckClassroomHits(main, day);
        CheckClassroomHits(main, CheckCalendarTarget(main, plan.PlanDate));
        Assert(days.Count(b => new ButtonAutomationPeer(b).GetItemStatus() == "已选择") == 1,
            "expected one school day announced as selected");
        var date = plan.PlanDate.SelectedDate;
        Assert(days[0].Focus() && days[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Right)) &&
            days[1].IsKeyboardFocused && days[1].MoveFocus(new TraversalRequest(FocusNavigationDirection.Left)) &&
            days[0].IsKeyboardFocused && date == plan.PlanDate.SelectedDate, "arrow focus changed the recording date");
    }

    private static void CheckClassroomScale()
    {
        // Render the production rows as detached roots, without changing the desktop DPI.
        string pipe = "NPEduTools.Test.controls." + Guid.NewGuid().ToString("N");
        var client = new RecordingClient(Application.Current.Dispatcher, pipe);
        client.Detach();
        var plan = new AutoRecordingWindow(pipe, client, () => { });
        var study = new NoiseWindow(pipe);
        try
        {
            study.UseStart.IsChecked = study.UseEnd.IsChecked = true;
            var rows = new StackPanel();
            foreach (FrameworkElement row in new FrameworkElement[] { plan.DayToolbar, study.ManualConfiguration })
            {
                ((Panel)row.Parent).Children.Remove(row);
                rows.Children.Add(row);
            }
            var root = new Border { Child = rows, UseLayoutRounding = true, Padding = new Thickness(88, 0, 40, 0) };
            // Materialize template children before overriding their inherited monitor DPI.
            root.Measure(new Size(840, 600));
            foreach (double dpi in new[] { 1, 1.25, 1.5 })
            foreach (double density in new[] { .8, .9, 1 })
            foreach (var size in new[] { new Size(760, 520), new Size(840, 600) })
            {
                VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi, dpi));
                root.Resources["WorkspaceTouchHeight"] = DesktopDensity.TouchSize(density, dpi);
                rows.LayoutTransform = new ScaleTransform(density, density);
                root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                Assert(VisualTreeHelper.GetDpi(study.StartEarlier).DpiScaleX == dpi, "time controls at wrong DPI");
                foreach (var day in new[] { plan.TodayButton, plan.TomorrowButton, plan.AfterTomorrowButton })
                    CheckClassroomTarget(root, day);
                var middle = RelativeBounds(plan.TomorrowButton, root);
                Assert(middle.Left - RelativeBounds(plan.TodayButton, root).Right >= 6 &&
                    RelativeBounds(plan.AfterTomorrowButton, root).Left - middle.Right >= 6, "day targets too close");
                foreach (var date in new[] { plan.PlanDate, study.ManualStartDate, study.ManualEndDate })
                    CheckCalendarTarget(root, date);
                foreach (FrameworkElement item in new FrameworkElement[] { study.StartEarlier, study.StartLater, study.ManualStartTime,
                    study.EndEarlier, study.EndLater, study.ManualEndTime, study.PickStartTime, study.PickEndTime, plan.NewDated })
                {
                    CheckClassroomTarget(root, item);
                    var bounds = RelativeBounds(item, root);
                    Assert(bounds.Right <= size.Width - 39 && bounds.Bottom <= size.Height + 1,
                        $"{item.Name} clipped at {size} / {dpi} DPI scale / {density}: {bounds}");
                }
            }
            Checks.Add("Detached time and date rows: 760×520 and 840×600, DPI 100/125/150%, density 80/90/100%, 44 DIP targets");
        }
        finally { study.Shutdown(); plan.Shutdown(); }
    }
}
