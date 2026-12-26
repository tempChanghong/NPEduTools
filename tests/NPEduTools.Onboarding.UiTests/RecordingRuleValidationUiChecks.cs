using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void CheckWeeklyRuleValidation(AutoRecordingWindow window, string path, DaySchedule source)
    {
        var store = new RecordingPlanBookStore(path);
        var legacy = store.Read().Recurring[1];
        var monday = (CheckBox)window.Weekdays.Children[0];
        window.Width = 840;
        window.Height = 580;
        window.AutoSections.SelectedIndex = 1;
        window.UpdateLayout();
        RecurringRecordingRule Saved() => store.Read().Recurring[0];
        bool MathSelected() => CalendarRecordingPlanner.Build(store.Read(), source.Date, source)
            .Single(p => !p.Fixed && p.Lesson.Number == 2).Selected;
        void Settle()
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            window.UpdateLayout();
        }
        void InViewport(FrameworkElement field)
        {
            Reachable(window, field);
            double y = field.TranslatePoint(new Point(), window.RuleScroll).Y;
            Assert(y >= -1 && y + field.ActualHeight <= window.RuleScroll.ViewportHeight + 1,
                $"{field.Name} clipped in editor: y={y}, height={field.ActualHeight}, viewport={window.RuleScroll.ViewportHeight}");
        }
        void TouchSave()
        {
            var button = window.ApplyRules;
            var center = new Point(button.ActualWidth / 2, button.ActualHeight / 2);
            Assert(window.InputHitTest(button.TranslatePoint(center, window)) is DependencyObject hit &&
                (hit == button || button.IsAncestorOf(hit)), "touch center missed the save button");
            var finger = new FixtureTouch(256, window, center);
            try
            {
                var down = new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchDownEvent };
                var up = new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchUpEvent };
                button.RaiseEvent(down);
                button.RaiseEvent(up);
                // Synthetic preview events do not receive OS mouse promotion on a standard WPF button.
                if (!down.Handled && !up.Handled) Press(button);
            }
            finally { finger.Stop(); }
        }
        void Reject(Control field, TextBlock error, string contains, string? png = null, bool keyboard = false)
        {
            byte[] original = File.ReadAllBytes(path);
            if (keyboard)
            {
                window.ApplyRules.Focus();
                KeyPress(window.ApplyRules, Key.Enter);
            }
            else TouchSave();
            Settle();
            Assert(original.SequenceEqual(File.ReadAllBytes(path)), $"invalid {error.Name} changed the saved plan");
            Assert(error.IsVisible && error.Text.Contains(contains) && field.IsKeyboardFocusWithin &&
                !window.ErrorText.Text.Contains("已保存") && !window.ErrorText.Text.Contains("固定时段"),
                $"expected {error.Name} on {field.Name}, got '{error.Text}' / '{window.ErrorText.Text}', focus={Keyboard.FocusedElement}");
            InViewport(field);
            InViewport(error);
            if (png is not null) Snapshot(window, png);
        }

        Assert(legacy.Enabled && legacy.Filter.Weekdays == 0 && MathSelected(), "empty legacy filter blocked loading");
        window.RuleName.Text = "  ";
        window.RuleFrom.SelectedDate = source.Date.ToDateTime(TimeOnly.MinValue);
        window.RuleUntil.SelectedDate = window.RuleFrom.SelectedDate.Value.AddDays(-1);
        window.Numbers.Text = "65";
        foreach (CheckBox day in window.Weekdays.Children) day.IsChecked = false;
        window.AllSubjects.IsChecked = false;
        window.RuleScroll.ScrollToEnd();
        Settle();
        Reject(window.RuleName, window.RuleNameError, "请填写规则名称", "weekly-name.png", keyboard: true);
        window.RuleName.Text = new string('课', 81);
        Assert(!window.RuleNameError.IsVisible, "name error remained during correction");
        Reject(window.RuleName, window.RuleNameError, "80");
        window.RuleName.Text = "周一录课";
        Reject(window.RuleUntil, window.RuleUntilError, "早于生效日期", "weekly-date.png");
        window.RuleUntil.SelectedDate = window.RuleFrom.SelectedDate;
        Checks.Add("Weekly validation: Enter finds the first error, name and date errors stay beside their fields at 840x580");

        window.LeadMinutes.SelectedIndex = -1;
        Reject(window.LeadMinutes, window.RuleMarginError, "提前录制");
        window.LeadMinutes.SelectedItem = 8;
        Press(window.SaveMargins);
        Settle();
        var partial = Saved();
        Assert(partial.Filter is { BeforeMinutes: 8, Weekdays: 127, AllSubjects: true } &&
            partial.Name != window.RuleName.Text && window.Numbers.Text == "65" && monday.IsChecked == false &&
            window.AllSubjects.IsChecked == false && MathSelected(), "margin-only save rejected or applied unrelated edits");
        window.RecordingMarginsDetails.IsExpanded = false;
        window.RuleScroll.ScrollToTop();
        Settle();
        Reject(monday, window.WeekdaysError, "至少选择一个生效星期", "weekly-weekdays.png");
        KeyPress(monday, Key.Space);
        Assert(monday.IsChecked == true && !window.WeekdaysError.IsVisible, "Space did not correct the focused weekday");
        Reject(window.Numbers, window.NumbersError, "1 到 64");
        window.Numbers.Text = "";
        Reject(window.AllSubjects, window.RuleSubjectsError, "请选择科目", "weekly-subjects.png");
        InViewport(window.Subjects);
        InViewport((ListBoxItem)window.Subjects.ItemContainerGenerator.ContainerFromIndex(0));
        Assert(!window.RuleSubjectHint.IsVisible, "redundant hint under the subject error");
        Checks.Add("Weekly validation: margins save independently, enabled rules need weekdays and subjects, Space corrects the weekday");

        window.RuleEnabled.IsChecked = false;
        monday.IsChecked = false;
        Press(window.ApplyRules);
        Settle();
        Assert(Saved() is { Enabled: false, Filter: { Weekdays: 0, AllSubjects: false, SubjectIds.Length: 0 } }
            && !MathSelected(), "disabled incomplete draft could not be saved");
        window.RuleEnabled.IsChecked = true;
        Reject(monday, window.WeekdaysError, "生效星期");
        monday.IsChecked = true;
        Reject(window.AllSubjects, window.RuleSubjectsError, "全部科目");
        window.Subjects.SelectedIndex = 0;
        Press(window.ApplyRules);
        Settle();
        Assert(Saved().Filter.LessonNumbers is { Length: 0 } && MathSelected(), "empty lesson numbers stopped matching all");
        var untouched = store.Read().Recurring[1];
        Assert(untouched.Id == legacy.Id && untouched.Enabled && untouched.Filter is { Weekdays: 0, AllSubjects: false },
            "saving a valid rule silently repaired a different legacy rule");
        Checks.Add("Weekly validation: empty disabled draft, re-enable, empty lesson numbers and an untouched old rule verified against the plan");

        window.Subjects.UnselectAll();
        window.RuleKind.SelectedIndex = 1;
        window.Numbers.Text = "invalid";
        window.RuleStart.Text = "25:00";
        window.RuleEnd.Text = "bad";
        Reject(window.RuleStart, window.RuleStartError, "开始时间");
        window.RuleStart.Text = "12:00";
        Reject(window.RuleEnd, window.RuleEndError, "结束时间");
        window.RuleEnd.Text = "12:00";
        Reject(window.RuleEnd, window.RuleEndError, "晚于", "weekly-time.png");
        window.RuleEnd.Text = "12:40";
        monday.IsChecked = false;
        Reject(monday, window.WeekdaysError, "生效星期");
        monday.IsChecked = true;
        Press(window.ApplyRules);
        Settle();
        Assert(Saved().IsFixed && CalendarRecordingPlanner.Build(store.Read(), source.Date, null)
            .Any(p => p.Fixed && p.Selected && p.Start.Hour == 12), "fixed plan incorrectly required subjects or lesson numbers");
        Checks.Add("Weekly validation: fixed time needs ordered values and a weekday, runs without timetable or lesson selection");
    }
}
