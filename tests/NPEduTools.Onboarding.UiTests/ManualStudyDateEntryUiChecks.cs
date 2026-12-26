using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;

internal static partial class Program
{
    private static DatePickerTextBox ManualDateEditor(DatePicker picker) =>
        (DatePickerTextBox)picker.Template.FindName("PART_TextBox", picker);

    private static void SettleManualDate(Window owner)
    {
        owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        owner.UpdateLayout();
    }

    private static void TypeManualDate(Window owner, DatePicker picker, string text)
    {
        picker.BringIntoView();
        SettleManualDate(owner);
        var input = ManualDateEditor(picker);
        Assert(input.Focus(), $"could not edit {picker.Name}");
        input.SelectAll();
        input.SelectedText = text;
        SettleManualDate(owner);
    }

    private static void CheckManualDateEntry(NoiseWindow panel, Window owner)
    {
        var start = panel.ManualStartDate;
        var end = panel.ManualEndDate;
        var savedClock = panel.ReservationNow;
        var day = new DateTime(2031, 4, 30);
        const string bad = "2031/4/31";
        void Blocked(bool first, string text, string expected)
        {
            var picker = first ? start : end;
            var error = first ? panel.StartDateProblem : panel.EndDateProblem;
            var earlier = first ? panel.StartEarlier : panel.EndEarlier;
            var later = first ? panel.StartLater : panel.EndLater;
            var time = first ? panel.ManualStartTime : panel.ManualEndTime;
            string before = time.Text;
            Assert(!panel.StartButton.IsEnabled && !earlier.IsEnabled && !later.IsEnabled &&
                !panel.ManualDraftSummary.IsVisible && panel.ManualDraftSummary.Text == "",
                $"pending {picker.Name} '{text}' became '{ManualDateEditor(picker).Text}' / '{error.Text}', " +
                $"save={panel.StartButton.IsEnabled}, earlier={earlier.IsEnabled}, later={later.IsEnabled}, summary='{panel.ManualDraftSummary.Text}'");
            Press(panel.StartButton);
            Press(later);
            Press(earlier);
            panel.RefreshManualLead();
            SettleManualDate(owner);
            Assert(ManualDateEditor(picker).Text == text && error.IsVisible && error.Text.Contains(expected) &&
                time.Text == before && !panel.StartButton.IsEnabled && !panel.ManualVerification.IsVisible,
                $"lost {picker.Name} draft '{text}' or error '{expected}': '{ManualDateEditor(picker).Text}', '{error.Text}'");
        }

        try
        {
            panel.ReservationNow = () => new DateTimeOffset(day.AddDays(-1).AddHours(10)).ToUniversalTime();
            SelectManualTimeOptions(panel, true, true);
            start.SelectedDate = end.SelectedDate = day;
            panel.ManualStartTime.Text = "19:00";
            panel.ManualEndTime.Text = "21:00";
            SettleManualDate(owner);
            Assert(panel.StartButton.IsEnabled && panel.ManualDraftSummary.Text.Contains("120 分钟"), "no valid baseline");
            TypeManualDate(owner, start, bad);
            Blocked(true, bad, "4 月没有 31 日");
            panel.ManualStartTime.Focus();
            Blocked(true, bad, "开始日期");
            Assert(!panel.ChooseTomorrow.IsChecked.GetValueOrDefault(), "rejected start highlighted the previous date");
            Snapshot(owner, "manual-invalid-start.png");
            start.IsDropDownOpen = true;
            SettleManualDate(owner);
            start.IsDropDownOpen = false;
            SettleManualDate(owner);
            Blocked(true, bad, "开始日期");
            start.IsDropDownOpen = true;
            SettleManualDate(owner);
            start.SelectedDate = day;
            start.IsDropDownOpen = false;
            SettleManualDate(owner);
            Assert(panel.StartButton.IsEnabled && !panel.StartDateProblem.IsVisible && ManualDateEditor(start).Text != bad,
                "choosing the old calendar date explicitly did not correct the draft");
            Checks.Add("Manual start: invalid text survives direct click, steps, blur, refresh and calendar cancel; same-day reselection works");

            TypeManualDate(owner, end, bad);
            KeyPress(ManualDateEditor(end), Key.Enter);
            Blocked(false, bad, "结束日期");
            Snapshot(owner, "manual-invalid-end.png");
            SelectManualTimeOptions(panel, true, false);
            Assert(panel.StartButton.IsEnabled && !panel.EndDateProblem.IsVisible, "hidden end blocked manual ending");
            SelectManualTimeOptions(panel, true, true);
            Blocked(false, bad, "结束日期");
            panel.ChooseTomorrow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(panel.StartButton.IsEnabled && end.SelectedDate == day && ManualDateEditor(end).Text != bad,
                "shortcut to the previous day did not clear the rejection");
            TypeManualDate(owner, end, "");
            panel.ManualEndTime.Focus();
            Blocked(false, "", "结束日期");
            panel.ChooseToday.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(panel.StartButton.IsEnabled && start.SelectedDate == day.AddDays(-1) && end.SelectedDate == start.SelectedDate,
                "today did not repair an empty endpoint");
            Checks.Add("Manual end: Enter, mode changes, empty input, tomorrow and today keep only applicable dates active");

            SelectManualTimeOptions(panel, true, false);
            TypeManualDate(owner, start, "2031/5/1");
            Assert(!panel.StartButton.IsEnabled && !panel.StartEarlier.IsEnabled, "unconfirmed date allowed old start");
            KeyPress(ManualDateEditor(start), Key.Enter);
            panel.ManualStartTime.Focus();
            SettleManualDate(owner);
            Assert(start.SelectedDate == day.AddDays(1) && panel.StartButton.IsEnabled && !panel.StartDateProblem.IsVisible,
                "a new date typed and confirmed with Enter did not replace the old selection");
            TypeManualDate(owner, start, "2031/5/");
            panel.ManualStartTime.Focus();
            Blocked(true, "2031/5/", "完整");
            TypeManualDate(owner, start, "2031/5");
            KeyPress(ManualDateEditor(start), Key.Enter);
            Blocked(true, "2031/5", "完整");
            SelectManualTimeOptions(panel, false, false);
            Assert(panel.StartButton.IsEnabled && !panel.StartDateProblem.IsVisible, "immediate start checked a hidden date");
            SelectManualTimeOptions(panel, true, false);
            panel.ManualStartTime.Focus();
            panel.ReservationNow = () => new DateTimeOffset(day.AddHours(10)).ToUniversalTime();
            Blocked(true, "2031/5", "完整");
            panel.ChooseToday.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(panel.StartButton.IsEnabled && start.SelectedDate == day, "could not repair start after midnight");
            Checks.Add("An incomplete month remains editable through Enter, immediate start and rollover, with no inferred first day");

            SelectManualTimeOptions(panel, true, true);
            end.SelectedDate = day.AddDays(1);
            panel.ManualStartTime.Text = "23:45";
            panel.ManualEndTime.Text = "00:15";
            TypeManualDate(owner, start, "2031年4月31日");
            panel.ManualStartTime.Focus();
            Blocked(true, "2031年4月31日", "4 月没有 31 日");
            panel.ChooseTomorrow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(panel.StartButton.IsEnabled && start.SelectedDate == day.AddDays(1) && end.SelectedDate == day.AddDays(2) &&
                panel.ManualDraftSummary.Text.Contains("次日 00:15"), "correcting start with tomorrow lost the overnight interval");
            Checks.Add("Tomorrow corrects a rejected start without moving an overnight end back to the same day");
        }
        finally { panel.ReservationNow = savedClock; }
    }

    private static void CheckCorrectedOvernightDates(NoiseWindow panel, Window owner, DateTime date)
    {
        TypeManualDate(owner, panel.ManualStartDate, "2031/4/31");
        panel.ManualStartTime.Focus();
        TypeManualDate(owner, panel.ManualEndDate, "2031/4");
        panel.ManualEndTime.Focus();
        SettleManualDate(owner);
        Assert(!panel.StartButton.IsEnabled && panel.StartDateProblem.IsVisible && panel.EndDateProblem.IsVisible,
            "one endpoint hid the other's rejected date");
        Snapshot(owner, "manual-invalid-both-840-600.png");
        TypeManualDate(owner, panel.ManualStartDate, date.ToString("d"));
        panel.ManualStartTime.Focus();
        Assert(!panel.StartButton.IsEnabled, "correcting one endpoint enabled both");
        TypeManualDate(owner, panel.ManualEndDate, date.AddDays(1).ToString("d"));
        panel.ManualEndTime.Focus();
        SettleManualDate(owner);
        Assert(panel.StartButton.IsEnabled && panel.ManualDraftSummary.IsVisible &&
            panel.ManualDraftSummary.Text.Contains("次日 00:15") && panel.ManualDraftSummary.Text.Contains("30 分钟") &&
            !panel.StartDateProblem.IsVisible && !panel.EndDateProblem.IsVisible,
            "valid typed dates did not restore the overnight preview");
        Snapshot(owner, "manual-dates-corrected-840-600.png");
        Checks.Add("Both manual dates corrected by typing, overnight preview ready for the verification and Host checks");
    }
}
