using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NPEduTools.App;

public partial class MainWindow
{
    // Keep no old report data or template controls alive while the two reads settle.
    private sealed record ReportReading(bool Manual, StudyWorkspaceReport.Session Identity,
        StudyReportTrend.Reading? Trend, string? FocusName, double? Top);
    private ReportReading? _pendingReportReading;

    private static FrameworkElement? ReportPart(DependencyObject root, string name)
    {
        if (root is FrameworkElement element && element.Name == name) return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (ReportPart(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
        return null;
    }

    private double? VisibleReportTop(FrameworkElement anchor)
    {
        if (!anchor.IsVisible) return null;
        double top = anchor.TranslatePoint(new Point(), WorkspaceReportScroll).Y;
        return top + anchor.ActualHeight > 0 && top < WorkspaceReportScroll.ViewportHeight ? top : null;
    }

    private void ReportReadingScrolled(object sender, ScrollChangedEventArgs e)
    {
        // Ignore layout clamping while summaries shrink to loading placeholders.
        if (_pendingReportReading is { } pending && e.OriginalSource == WorkspaceReportScroll &&
            e.VerticalChange != 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            _pendingReportReading = pending with { Top = null, FocusName = null };
    }

    private void RememberReportReading()
    {
        // A second refresh while still loading carries forward only the original reading.
        if (_workspaceOpenReport is not { } summary) return;
        _workspaceOpenReport = null;
        if (summary.Content is not StudyWorkspaceReport { Identity: { } identity }) return;
        var trend = ReportPart(WorkspaceReportDetails, "ReportTrend") as StudyReportTrend;
        string? focus = null;
        if (WorkspaceReportDetails.IsKeyboardFocusWithin)
            focus = Keyboard.FocusedElement is FrameworkElement { Name.Length: > 0 } focused
                ? focused.Name : nameof(WorkspaceReportDetails);
        _pendingReportReading = new(summary == WorkspaceManualReport, identity,
            trend?.Report is null ? null : trend.CurrentReading, focus, VisibleReportTop(WorkspaceReportDetails));
        if (focus is not null) WorkspaceReportScroll.Focus();
    }

    private void ApplyWorkspaceReport(ContentControl target, StudyWorkspaceReport report)
    {
        // A later reply may reorder both sources, even after the reader has resumed.
        FrameworkElement anchor = WorkspaceManualReport.IsKeyboardFocusWithin ? WorkspaceManualReport :
            WorkspaceSchoolReport.IsKeyboardFocusWithin ? WorkspaceSchoolReport :
            WorkspaceReportTools.IsKeyboardFocusWithin ? WorkspaceReportTools : WorkspaceReportDetails;
        double? top = VisibleReportTop(anchor);
        ReportReading? resume = null;
        bool returnFocus = false;
        if (_pendingReportReading is { } pending && pending.Manual == (target == WorkspaceManualReport))
        {
            _pendingReportReading = null;
            returnFocus = pending.FocusName is not null && WorkspaceReportScroll.IsKeyboardFocused;
            if (pending.Identity.Matches(report.Identity))
            {
                resume = pending;
                _workspaceOpenReport = target;
            }
        }

        target.Content = resume is null ? report : report with { IsDetailsOpen = true };
        ArrangeReportGroups();
        UpdateWorkspaceReportDetails();

        if (resume is not null)
        {
            WorkspaceReportScroll.UpdateLayout();
            if (resume.Trend is { } reading && ReportPart(WorkspaceReportDetails, "ReportTrend") is StudyReportTrend trend)
                trend.RestoreReading(reading);
            // Never take focus back from the refresh button or another destination.
            if (WorkspaceRefreshReports.IsKeyboardFocused || WorkspaceReportScroll.IsKeyboardFocused)
            {
                anchor = WorkspaceReportDetails;
                top = resume.Top;
            }
            if (returnFocus)
            {
                var part = ReportPart(WorkspaceReportDetails, resume.FocusName!);
                if (part is not { IsVisible: true, IsEnabled: true, Focusable: true } || !part.Focus())
                    WorkspaceReportDetails.Focus();
            }
        }
        else if (returnFocus)
        {
            FocusWorkspaceReport(target);
            return;
        }
        if (top is not { } previous || !anchor.IsVisible) return;
        WorkspaceReportScroll.UpdateLayout();
        double current = anchor.TranslatePoint(new Point(), WorkspaceReportScroll).Y;
        WorkspaceReportScroll.ScrollToVerticalOffset(WorkspaceReportScroll.VerticalOffset + current - previous);
        WorkspaceReportScroll.UpdateLayout();
    }
}
