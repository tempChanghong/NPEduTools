using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void CheckPlanDates(AutoRecordingWindow window, string path, DaySchedule source)
    {
        var store = new RecordingPlanBookStore(path);
        var start = source.Date.ToDateTime(TimeOnly.MinValue);
        var until = start.AddDays(14);
        const string bad = "2031/4/31";
        byte[] Original() => File.ReadAllBytes(path);
        void Drain()
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            window.UpdateLayout();
        }
        DatePickerTextBox Input(DatePicker date) => (DatePickerTextBox)date.Template.FindName("PART_TextBox", date);
        void Type(DatePicker date, string value)
        {
            date.BringIntoView();
            Drain();
            var input = Input(date);
            Assert(input.Focus(), $"could not type in {date.Name}");
            input.SelectAll();
            input.SelectedText = value;
        }
        void Save(Button button)
        {
            button.Focus();
            Assert(button.IsEnabled, $"{button.Name} disabled");
            Press(button);
            Drain();
        }
        bool MayMath()
        {
            var lesson = source.Lessons[0];
            var may = source with { Date = source.Date.AddDays(28),
                Lessons = [lesson with { Start = lesson.Start.AddDays(28), End = lesson.End.AddDays(28) }] };
            return CalendarRecordingPlanner.Build(store.Read(), may.Date, may).Single().Selected;
        }

        window.Width = 840;
        window.Height = 600;
        window.AutoSections.SelectedIndex = 1;
        Drain();
        var original = Original();
        window.RuleName.Text = "数学周练";
        Type(window.RuleFrom, "2031/4/7");
        Type(window.RuleUntil, bad);
        Save(window.ApplyRules);
        Assert(Original().SequenceEqual(original) && Input(window.RuleUntil).Text == bad &&
            window.RuleUntilError.IsVisible && !window.ErrorText.Text.Contains("已保存") &&
            window.RuleUntil.IsKeyboardFocusWithin, "invalid end date silently saved an unlimited rule");
        Reachable(window, window.RuleUntilError);
        Snapshot(window, "weekly-invalid-date.png");
        window.RuleList.SelectedIndex = 1;
        Assert(!window.RuleUntilError.IsVisible && Input(window.RuleUntil).Text == "", "error leaked to another rule");
        window.RuleList.SelectedIndex = 0;
        Assert(Input(window.RuleUntil).Text == bad && window.RuleUntilError.IsVisible &&
            window.RuleName.Text == "数学周练", "switching lost the rejected draft");
        window.RecordingMarginsDetails.IsExpanded = true;
        window.LeadMinutes.SelectedItem = 8;
        Save(window.SaveMargins);
        var partial = store.Read().Recurring[0];
        Assert(partial.Filter.BeforeMinutes == 8 && partial.From is null && partial.Until is null &&
            partial.Name == "上午课程" && Input(window.RuleUntil).Text == bad, "margin save consumed the date draft");
        Type(window.RuleUntil, "2031/4/21");
        Save(window.ApplyRules);
        Assert(!window.RuleUntilError.IsVisible && store.Read().Recurring[0].Until == DateOnly.FromDateTime(until)
            && !MayMath(), "corrected end date was not applied to May lessons");
        Checks.Add("Weekly dates: invalid text survives switching and margin-only saves, corrected boundary changes May plans");

        original = Original();
        Type(window.RuleUntil, bad);
        Input(window.RuleUntil).RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        Drain();
        Assert(window.RuleUntilError.IsVisible && Input(window.RuleUntil).Text == bad,
            "Enter lost the invalid text or left the earlier success receipt");
        Save(window.ApplyRules);
        Assert(original.SequenceEqual(Original()) && window.ErrorText.Text == "", "old date accepted after Enter");
        window.RuleUntil.IsDropDownOpen = true;
        Drain();
        window.RuleUntil.IsDropDownOpen = false;
        Drain();
        Assert(window.RuleUntil.SelectedDate == until && window.RuleUntilError.IsVisible &&
            Input(window.RuleUntil).Text == bad, "calendar cancel discarded the invalid draft or changed the selection");
        window.RuleUntil.IsDropDownOpen = true;
        Drain();
        window.RuleUntil.SelectedDate = until;
        window.RuleUntil.IsDropDownOpen = false;
        Drain();
        Assert(!window.RuleUntilError.IsVisible && Input(window.RuleUntil).Text != bad, "reselecting the old date failed");
        Type(window.RuleUntil, "2031/5");
        Save(window.ApplyRules);
        Assert(Input(window.RuleUntil).Text == "2031/5" && window.RuleUntilError.IsVisible &&
            Original().SequenceEqual(original), "incomplete date was silently converted to the first of the month");
        Type(window.RuleUntil, "2031/4/21");
        Type(window.RuleFrom, "2031/4/30");
        Save(window.ApplyRules);
        Assert(window.RuleUntilError.Text.Contains("早于") && Original().SequenceEqual(original), "reversed range saved");
        Type(window.RuleFrom, bad);
        Save(window.ApplyRules);
        Assert(window.RuleFromError.IsVisible && Original().SequenceEqual(original), "invalid start date saved");
        Save(window.RestoreRule);
        Assert(!window.RuleFromError.IsVisible && window.RuleFrom.SelectedDate == start, "restore lost the old start date");
        Type(window.RuleUntil, "");
        Save(window.ApplyRules);
        Assert(store.Read().Recurring[0].Until is null && MayMath(), "intentional clear did not remove the end date");
        Checks.Add("Weekly dates: Enter, calendar reselection, reversed range, reset and intentional clear remain distinct");

        window.AutoSections.SelectedIndex = 2;
        Drain();
        original = Original();
        window.PauseThrough.SelectedDate = start.AddDays(3);
        Type(window.PauseThrough, bad);
        Save(window.SavePause);
        Assert(original.SequenceEqual(Original()) && window.PauseFeedback.Text.Contains("日期无效") &&
            Input(window.PauseThrough).Text == bad, "invalid pause committed the previous unconfirmed selection");
        Snapshot(window, "pause-invalid-date.png");
        Save(window.ResetPause);
        Assert(Input(window.PauseThrough).Text == "" && !window.SavePause.IsEnabled, "reset did not clear invalid pause");
        Type(window.PauseThrough, "2031/4/10");
        Save(window.SavePause);
        Assert(store.Read().PauseThrough == source.Date.AddDays(3), "pause correction did not save");
        Type(window.PauseThrough, bad);
        Save(window.SavePause);
        Save(window.ResetPause);
        Assert(window.PauseThrough.SelectedDate == start.AddDays(3) && !window.PauseFeedback.IsVisible &&
            window.ReleasePause.IsVisible && Input(window.PauseThrough).Text != bad, "same-date reset retained rejected text");
        Save(window.ReleasePause);
        Assert(store.Read().PauseThrough is null, "explicit release broken");
        Checks.Add("Pause through: reject fallback to unsaved or saved dates, restore and release explicitly");

        window.AutoSections.SelectedIndex = 0;
        Drain();
        var picker = window.PlanDate;
        picker.DisplayDateStart = start;
        picker.DisplayDateEnd = start.AddDays(30);
        window.Plans.SelectedIndex = 0;
        original = Original();
        Type(picker, "");
        Assert(!window.OnlyExplicit.IsEnabled && !window.NewDated.IsEnabled && !window.DayExclude.IsEnabled,
            "blank draft left previous date writable");
        window.Plans.Focus();
        Drain();
        Assert(picker.SelectedDate == start && Input(picker).Text.Length > 0 &&
            window.OnlyExplicit.IsEnabled, "required date not restored after blur");
        Type(picker, "2031/6/1");
        window.Plans.Focus();
        Drain();
        Assert(window.PlanDateError.IsVisible && !window.OnlyExplicit.IsEnabled && !window.DayExclude.IsEnabled &&
            !window.NewDated.IsEnabled && Input(picker).Text == "2031/6/1" && picker.SelectedDate == start &&
            picker.DisplayDateEnd == start.AddDays(30),
            $"out-of-range date moved the date target or left old controls active: text={Input(picker).Text}, " +
            $"selection={picker.SelectedDate}, end={picker.DisplayDateEnd}, error={window.PlanDateError.IsVisible}");
        window.OnlyExplicit.IsChecked = true;
        window.OnlyExplicit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert(original.SequenceEqual(Original()), "queued click changed the old day's policy");
        Snapshot(window, "day-invalid-date.png");
        Type(picker, "2031-04-06");
        window.Plans.Focus();
        Drain();
        Assert(Input(picker).Text == "2031-04-06" && picker.SelectedDate == start && picker.DisplayDateStart == start &&
            window.PlanDateError.IsVisible && !window.NewDated.IsEnabled, "past date was reformatted or made writable");
        Type(picker, "2031/4/7");
        window.Plans.Focus();
        Drain();
        Assert(window.OnlyExplicit.IsEnabled && window.NewDated.IsEnabled && !window.PlanDateError.IsVisible,
            "correcting the same day did not restore day actions");
        Type(picker, "2031/5");
        window.Plans.Focus();
        Drain();
        Assert(picker.SelectedDate == start && !window.NewDated.IsEnabled && Input(picker).Text == "2031/5",
            "incomplete day selected another date");
        Type(picker, "  ");
        window.Plans.Focus();
        Drain();
        Assert(picker.SelectedDate == start && window.NewDated.IsEnabled && !window.PlanDateError.IsVisible,
            "blank day did not return to its last confirmed date");
        Checks.Add("Day target: block stale writes while editing, restore blank on blur and recover after invalid input");
    }
}
