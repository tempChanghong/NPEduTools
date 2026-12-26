using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void WorkspaceReportReadingCheck(StudyReportData schoolData, StudyReportData manualData)
    {
        string pipe = "NPEduTools.Test.reading." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var schoolState = new StudyReportState(Guid.NewGuid(), "schedule", false, "Report", 0, schoolData);
        var manualState = new StudyReportState(Guid.NewGuid(), "manual", false, "Manual", 0, manualData);
        TaskCompletionSource? holdSchool = null, holdManual = null;
        int schoolReads = 0;
        bool failed = false;
        var server = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            bool school = request.Capability == "study.report.status";
            if (!school && request.Capability != "manual.study.report.status")
                return new(1, request.RequestId, "Rejected", "UNSUPPORTED", "");
            var response = school ? schoolState : manualState;
            var gate = school ? holdSchool : holdManual;
            if (school) Interlocked.Increment(ref schoolReads);
            if (gate is not null) await gate.Task.WaitAsync(stop.Token);
            return school && failed ? new(1, request.RequestId, "Rejected", "UNSUPPORTED", "") :
                new(1, request.RequestId, "Succeeded", null, "", StudyReport: response);
        }, stop.Token));
        var main = PrivateWorkspace(pipe);
        try
        {
            Exercise(main, owner =>
            {
                main.Width = 840; main.Height = 600;
                var school = (ContentControl)main.FindName("WorkspaceSchoolReport");
                var manual = (ContentControl)main.FindName("WorkspaceManualReport");
                var details = (ContentControl)main.FindName("WorkspaceReportDetails");
                var scroll = (ScrollViewer)main.FindName("WorkspaceReportScroll");
                var refresh = Button(main, "WorkspaceRefreshReports");
                StudyReportTrend Trend() => (StudyReportTrend)Find(details, "WorkspaceReportTrend");
                void WaitForReports() => PumpUntil(() =>
                    school.Content is StudyWorkspaceReport { State: not WorkspaceReportState.Loading } &&
                    manual.Content is StudyWorkspaceReport { State: not WorkspaceReportState.Loading }, "reports did not settle");
                void Refresh() { Press(refresh); WaitForReports(); }
                void UpdateManual()
                {
                    manualState = manualState with { Version = Guid.NewGuid().ToString() };
                    WorkspaceCall(main, "ObserveManualReport", manualState with { Data = null });
                }
                WorkspaceCall(main, "ShowStudyWorkspace", "Reports");
                WaitForReports();
                OpenDetails(school);
                main.UpdateLayout();
                var trend = Trend();
                trend.Raw.IsChecked = true;
                Assert(trend.Plot.Focus(), "cannot focus the original plot");
                for (int i = 0; i <= 20; i++) KeyPress(trend.Plot, Key.Right);
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 16);
                main.UpdateLayout();
                double top = Bounds(details, scroll).Top;
                Assert(trend.MinuteHeading.Text.StartsWith("19:00:00"), "reference minute unavailable");
                Snapshot(main, "report-before-refresh.png");

                var corrected = schoolData with { Raw = schoolData.Raw with { Trend = schoolData.Raw.Trend
                    .Select(p => p.Seconds == 1200 ? p with { Mean = -41.7 } : p).ToArray() } };
                schoolState = schoolState with { Data = corrected };
                holdManual = new(TaskCreationOptions.RunContinuationsAsynchronously);
                UpdateManual();
                Assert(details.Content is null && !details.IsVisible, "old report stayed visible during refresh");
                PumpUntil(() => details.IsVisible && manual.Content is StudyWorkspaceReport { State: WorkspaceReportState.Loading },
                    "school reading waited on manual reply");
                trend = Trend();
                Assert(trend.Plot.IsKeyboardFocused && trend.Raw.IsChecked == true && trend.MinuteHeading.Text.StartsWith("19:00:00")
                    && trend.Detail.Text.Contains("-41.7"), $"did not restore corrected minute: {trend.Readout.Text}, focus {(Keyboard.FocusedElement as FrameworkElement)?.Name}");
                holdManual.SetResult(); holdManual = null;
                WaitForReports();
                Assert(Math.Abs(Bounds(details, scroll).Top - top) <= 1 && trend.Plot.IsKeyboardFocused, "late manual report displaced school reading");
                Snapshot(main, "report-corrected-minute.png");
                KeyPress(trend.Plot, Key.Right);
                Assert(trend.MinuteHeading.Text.StartsWith("19:01:00"), "first arrow key after refresh missed the plot");
                Snapshot(main, "report-after-right.png");
                Checks.Add("Automatic manual update preserves the corrected school minute, unit, plot focus and viewport through late reordering.");

                holdSchool = new(TaskCreationOptions.RunContinuationsAsynchronously);
                int before = schoolReads;
                UpdateManual();
                PumpUntil(() => schoolReads > before && manual.Content is StudyWorkspaceReport { HasData: true }, "manual reply did not arrive first");
                var older = holdSchool; holdSchool = null;
                Refresh();
                older.SetResult();
                Assert(details.IsVisible && Trend().MinuteHeading.Text.StartsWith("19:01:00") && refresh.IsKeyboardFocused &&
                    Math.Abs(Bounds(details, scroll).Top - top) <= 1, "consecutive refresh lost the reading or stole button focus");

                holdSchool = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Assert(Trend().Plot.Focus(), "cannot focus restored plot");
                UpdateManual();
                PumpUntil(() => manual.Content is StudyWorkspaceReport { HasData: true }, "manual reply missing");
                Assert(manual.Focus(), "cannot move to manual summary");
                holdSchool.SetResult(); holdSchool = null;
                WaitForReports();
                Assert(manual.IsKeyboardFocused && details.IsVisible, "late reply stole the new focus");
                Refresh();
                Assert(refresh.IsKeyboardFocused && Trend().Raw.IsChecked == true, "explicit refresh moved focus or changed unit");
                Checks.Add("Superseded reads transfer only the pending selection. Active navigation and the refresh button keep keyboard focus.");

                // Make the pending page tall enough for a deliberate scroll, independent of DPI.
                manual.MinHeight = scroll.ViewportHeight + 100;
                main.UpdateLayout();
                holdSchool = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Assert(Trend().Plot.Focus(), "cannot focus the plot before scrolling");
                UpdateManual();
                PumpUntil(() => manual.Content is StudyWorkspaceReport { HasData: true }, "manual summary unavailable during scroll");
                main.UpdateLayout();
                scroll.ScrollToVerticalOffset(60);
                main.UpdateLayout();
                holdSchool.SetResult(); holdSchool = null;
                WaitForReports();
                Assert(Math.Abs(scroll.VerticalOffset - 60) <= 1 && !Trend().Plot.IsKeyboardFocused,
                    "resumed report undid a deliberate scroll during loading");
                manual.ClearValue(FrameworkElement.MinHeightProperty);
                main.UpdateLayout();
                Checks.Add("Scrolling while awaiting the school report overrides the old viewport and focus.");

                trend = Trend();
                trend.Estimate.IsChecked = true;
                Assert(trend.Next.Focus(), "step button not focusable");
                schoolState = schoolState with { Data = corrected with { Estimated = null } };
                UpdateManual();
                WaitForReports();
                trend = Trend();
                Assert(trend.Next.IsKeyboardFocused && !trend.Switch.IsVisible && trend.Raw.IsChecked == true &&
                    !trend.Marker.IsVisible, "lost step focus or kept an estimate selection on the raw channel");
                Press(trend.Next);
                schoolState = schoolState with { Data = corrected with { Estimated = null, Raw = corrected.Raw with { Trend = [] } } };
                UpdateManual();
                WaitForReports();
                Assert(Trend().Empty.IsVisible && details.IsKeyboardFocused, "vanished controls stranded focus or stale values");
                Checks.Add("Unavailable channels fall back to overview, and lost minute controls return focus to the current details.");

                schoolState = schoolState with { Data = corrected };
                failed = true;
                UpdateManual();
                WaitForReports();
                Assert(!details.IsVisible && school.IsKeyboardFocused && school.Content is StudyWorkspaceReport { State: WorkspaceReportState.Failed },
                    "failed report remained open or did not return focus to the summary");
                failed = false;
                Refresh();
                Assert(!details.IsVisible, "retry resurrected a failed selection");
                foreach (var next in new[] {
                    schoolState with { Data = corrected with { Window = new(schoolData.Window.Start.AddDays(1), schoolData.Window.End.AddDays(1)) } },
                    schoolState with { Data = corrected with { Window = new(schoolData.Window.Start, schoolData.Window.End.AddSeconds(1)) } },
                    schoolState with { Data = corrected with { Window = new(schoolData.Window.Start.ToUniversalTime(), schoolData.Window.End.ToUniversalTime()) } },
                    schoolState with { InstanceId = Guid.NewGuid() },
                    schoolState with { InstanceId = Guid.Empty },
                    schoolState with { Version = "replacement" },
                    schoolState with { Version = null } })
                {
                    OpenDetails(school);
                    var previous = schoolState;
                    schoolState = next;
                    Refresh();
                    Assert(!details.IsVisible && details.Content is null, "unverified report inherited open details");
                    schoolState = previous;
                    Refresh();
                }
                OpenDetails(school);
                holdSchool = new(TaskCreationOptions.RunContinuationsAsynchronously);
                before = schoolReads;
                UpdateManual();
                PumpUntil(() => schoolReads > before && manual.Content is StudyWorkspaceReport { HasData: true }, "second source not ready");
                OpenDetails(manual);
                holdSchool.SetResult(); holdSchool = null;
                WaitForReports();
                Assert(details.Content == manual.Content && details.IsKeyboardFocused, "old selection replaced a deliberate source switch");
                holdSchool = new(TaskCreationOptions.RunContinuationsAsynchronously);
                before = schoolReads;
                OpenDetails(school);
                Press(refresh);
                PumpUntil(() => schoolReads > before, "leaving-page read did not start");
                WorkspaceCall(main, "HomeNavClicked", main, new RoutedEventArgs());
                holdSchool.SetResult(); holdSchool = null;
                WorkspaceCall(main, "ShowStudyWorkspace", "Reports");
                WaitForReports();
                Assert(!details.IsVisible, "leaving the page retained a report selection");
                Checks.Add("Failure/retry, new period, class instance, version loss, source switch and navigation discard the old selection.");
                owner.Close();
            });
        }
        finally
        {
            main.Close(); stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
