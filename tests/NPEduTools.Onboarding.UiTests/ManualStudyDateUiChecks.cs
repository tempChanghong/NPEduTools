using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Host;

internal static partial class Program
{
    private static void SelectManualTimeOptions(NoiseWindow window, bool reserve, bool timedEnd)
    {
        var view = WorkspacePanel.View(window)!;
        ((RadioButton)Find(view, reserve ? "UseStart" : "ManualStartNow")).IsChecked = true;
        ((RadioButton)Find(view, timedEnd ? "UseEnd" : "ManualEndManually")).IsChecked = true;
    }

    private static void CheckReservationDraft(NoiseWindow window, Window owner)
    {
        var clock = window.ReservationNow;
        var day = DateTime.Today;
        try
        {
            window.ReservationNow = () => new DateTimeOffset(day.AddDays(1).AddHours(10)).ToUniversalTime();
            SelectManualTimeOptions(window, true, true);
            Assert(window.ManualStartDate.SelectedDate == day.AddDays(1) && window.ManualEndDate.SelectedDate == day.AddDays(1)
                && window.ChooseToday.IsChecked == true, "untouched dates stayed on yesterday");
            window.ManualStartTime.Text = "19:01";
            window.ReservationNow = () => new DateTimeOffset(day.AddDays(2).AddHours(10)).ToUniversalTime();
            window.RefreshManualLead();
            Assert(window.ManualStartDate.SelectedDate == day.AddDays(1) && window.ManualEndDate.SelectedDate == day.AddDays(2)
                && !window.StartButton.IsEnabled && window.ManualDraftProblem.Text.Contains("开始时间已过")
                && window.ManualDraftSummary.Text == "", "rollover overwrote edited start or accepted an expired time");
            Snapshot(owner, "manual-expired.png");
            window.ManualEndTime.Text = "21:30";
            window.ChooseTomorrow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(window.ManualStartDate.SelectedDate == window.ManualEndDate.SelectedDate &&
                window.ManualDraftSummary.Text.Contains("明天") && window.ManualTimeHint.Text.Contains("18:59")
                && window.StartButton.IsEnabled, "shortcut lost date or saved display lead");
            Click(window, "PickStartTime");
            window.ManualHour.SelectedIndex = 20;
            window.ManualMinute.SelectedIndex = 10;
            Assert(!window.StartButton.IsEnabled && window.ManualStartTime.Text == "19:01", "selection was applied without confirmation");
            Snapshot(owner, "manual-time-picker.png");
            Click(window, "ApplyManualTime");
            Assert(window.ManualStartTime.Text == "20:10" && window.ManualDraftSummary.Text.Contains("80 分钟"), "picker did not update the preview");
            window.ManualEndTime.Text = "00:";
            Click(window, "PickEndTime");
            Assert(!window.ApplyManualTime.IsEnabled && window.ManualMinute.SelectedIndex < 0, "incomplete time silently defaulted");
            Click(window, "CancelManualTime");
            Assert(window.ManualEndTime.Text == "00:" && !window.StartButton.IsEnabled, "cancel replaced partial input");
            SelectManualTimeOptions(window, true, false);
            Assert(window.ManualDraftSummary.Text.Contains("最晚 23:10"), "manual end lacks its three-hour limit");
            Checks.Add("Simulated midnight refreshes only untouched dates. Expired drafts, shortcuts, lead preview, touch picker, partial input and manual end validated.");
        }
        finally { window.ReservationNow = clock; }
    }

    private static void RunManualDateBoundaryChecks(NoiseWindow window, ManualStudyService manual)
    {
        var previous = SynchronizationContext.Current;
        var context = new QuickEventContext();
        Exception? eventError = null;
        void OnError(object sender, DispatcherUnhandledExceptionEventArgs e) { eventError = e.Exception; e.Handled = true; }
        Application.Current.DispatcherUnhandledException += OnError;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var initial = manual.Status();
            foreach (bool start in new[] { true, false })
            foreach (bool minimum in new[] { true, false })
            {
                SelectManualTimeOptions(window, reserve: start, timedEnd: !start);
                var date = (DatePicker)window.FindName(start ? "ManualStartDate" : "ManualEndDate");
                var time = (TextBox)window.FindName(start ? "ManualStartTime" : "ManualEndTime");
                date.SelectedDate = minimum ? DateTime.MinValue.Date : DateTime.MaxValue.Date;
                time.Text = minimum ? "00:00" : "23:59";
                Assert(!window.StartButton.IsEnabled && window.ManualConfiguration.IsEnabled &&
                    window.SaveDeviceButton.IsEnabled && window.ManualDraftSummary.Text == "",
                    "invalid date left submission enabled or locked unrelated controls");
                Click(window, "StartButton");
                Assert(eventError is null && manual.Status() == initial, "invalid manual date changed the session: " + eventError);
                Assert(!string.IsNullOrWhiteSpace(window.ManualDraftProblem.Text) &&
                    date.SelectedDate == (minimum ? DateTime.MinValue.Date : DateTime.MaxValue.Date) && time.Text == (minimum ? "00:00" : "23:59"),
                    "invalid manual date has no feedback or its draft was discarded");
                Checks.Add($"manual {(start ? "start" : "end")}/{(minimum ? "minimum" : "maximum")} date: local validation has no unhandled event, session mutation or lost draft; timezone={TimeZoneInfo.Local.Id}");
            }
        }
        finally
        {
            Application.Current.DispatcherUnhandledException -= OnError;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
