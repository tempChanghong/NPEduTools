using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private UniformGrid? _homeShortcutGrid;
    private DateTime? _homeStudyStart, _homeRecordingStart;
    private readonly StudyDisplayReturn _homeSchoolDisplay = new(), _homeManualDisplay = new();
    private bool _homeSchoolPresentationPriority, _homeHomeworkBusy;
    private string? _schoolHomeworkHint, _manualHomeworkHint;
    private readonly System.Windows.Threading.DispatcherTimer _homeRecoveryExpiry = new();
    private StudyDisplayReturn? _homeRecoveryTarget;

    private static void SetTaskEmphasis(Button action, bool active)
    {
        if (action.Tag is bool previous && previous == active) return;
        action.Tag = active;
        action.SetResourceReference(StyleProperty, active ? "TeacherPrimary" : "TeacherButton");
    }

    private static void ShowHomeSchedule(TextBlock label, string summary, DateTime? start)
    {
        if (label.Text == summary) return;
        // Reset even an empty placeholder before switching between plain status and formatted runs.
        label.Text = summary;
        if (start is null) return;

        // Only typography depends on formatting. Preserve the full summary for assistive technology.
        int source = summary.LastIndexOf(" · ", StringComparison.Ordinal);
        if (source < 0) return;
        var main = new Run(summary[..source]) { FontWeight = FontWeights.SemiBold };
        main.SetResourceReference(TextElement.ForegroundProperty, "TeacherTextBrush");
        label.Inlines.Clear();
        label.Inlines.Add(main);
        label.Inlines.Add(new Run(summary[source..]) { FontSize = 13 });
    }

    private void UpdateHomeTimeline()
    {
        // These are school wall clocks. Never convert them to the PC's local time.
        HomeNextMarker.Visibility = _homeRecordingStart.HasValue || _homeStudyStart.HasValue
            ? Visibility.Visible : Visibility.Collapsed;
        bool recordingFirst = _homeRecordingStart.HasValue &&
            (!_homeStudyStart.HasValue || _homeRecordingStart < _homeStudyStart);
        int recordingRow = recordingFirst ? 0 : 1;
        if (Grid.GetRow(HomeRecordingRow) == recordingRow) return;
        Grid.SetRow(HomeRecordingRow, recordingRow);
        Grid.SetRow(HomeStudyRow, 1 - recordingRow);
        HomeRecordingPlan.TabIndex = HomeRecordingNoticeAction.TabIndex = recordingRow;
        HomeStudyPlan.TabIndex = 1 - recordingRow;
    }

    private void HomeLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement page) return;
        bool compact = page.ActualWidth < 500;
        HomeCurrentTasks.Columns = compact ? 1 : 2;
        var labelDock = compact ? Dock.Top : Dock.Left;
        DockPanel.SetDock(HomeStudyLabel, labelDock);
        DockPanel.SetDock(HomeRecordingLabel, labelDock);
        bool stackStatus = page.ActualWidth < 720;
        DockPanel.SetDock(HomeNotifications, page.ActualWidth < 340 ? Dock.Bottom : Dock.Right);
        Grid.SetColumnSpan(ClassroomModeCard, stackStatus ? 2 : 1);
        Grid.SetColumnSpan(HomeSchoolRow, stackStatus ? 2 : 1);
        Grid.SetColumn(HomeSchoolRow, stackStatus ? 0 : 1);
        Grid.SetRow(HomeSchoolRow, stackStatus ? 1 : 0);
        if (_homeShortcutGrid is not null) _homeShortcutGrid.Columns = HomeShortcutColumns(page.ActualWidth);
    }

    private static int HomeShortcutColumns(double width) => width >= 720 ? 3 : width >= 500 ? 2 : 1;

    private void HomeShortcutsLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UniformGrid grid)
        {
            _homeShortcutGrid = grid;
            grid.Columns = HomeShortcutColumns(HomePage.ViewportWidth);
        }
    }

    private void HomeSchoolConnectionClicked(object sender, RoutedEventArgs e) => ShowSettingsCategory("Npep");

    private void ObserveHomeSchool(HostResponse? response)
    {
        HomeSchoolStatus.Text = response?.Npep is { } connection ? NpepConnectionPresentation.HomeStatus(connection, DateTimeOffset.Now) : "连接状态待确认";
        _homeSchoolPresentationPriority = response is not null &&
            (SchoolStudyTakesPriority(response) || response.Study?.ProjectionPriority == true);
        ObserveHomeHomework(_homeSchoolDisplay, response);
    }

    private void ObserveHomeHomework(StudyDisplayReturn display, HostResponse? response)
    {
        var study = response is not null && !SchoolLinkWithdrawn(response) ? response.Study : null;
        bool hasHomework = study is { Homework: { State: "READY", Chunks: > 0 } } && study.Settings?.Homework.Enabled != false;
        display.Observe(hasHomework ? study : null);
        string? hint = study switch
        {
            _ when response is null => "自习状态待更新",
            { ProjectionPriority: true } => "学校投影优先",
            { Phase: "Preparing" or "Active", ClockReady: false } => "自习时间待确认",
            { Phase: "Preparing" or "Active" } when !hasHomework => "暂无可展示的作业",
            _ => null
        };
        if (display == _homeSchoolDisplay) _schoolHomeworkHint = hint;
        else _manualHomeworkHint = hint;
        RefreshHomeHomeworkAction();
    }

    private void RefreshHomeHomeworkAction()
    {
        _homeRecoveryExpiry.Stop();
        var school = _homeSchoolDisplay.Remaining;
        var manual = _homeSchoolPresentationPriority ? null : _homeManualDisplay.Remaining;
        var target = school > TimeSpan.Zero ? _homeSchoolDisplay : manual > TimeSpan.Zero ? _homeManualDisplay : null;
        bool blocked = !_homeHomeworkBusy && target is not null && SchoolStudyPresentationBlocked;
        _homeRecoveryTarget = _homeHomeworkBusy || blocked ? null : target;
        HomeHomeworkButton.IsEnabled = _homeRecoveryTarget is not null;
        HomeHomeworkHint.Text = _homeHomeworkBusy ? "正在恢复…" :
            blocked ? "当前暂不能切回全屏" :
            target == _homeSchoolDisplay ? "学校定时自习" :
            target == _homeManualDisplay ? "手动自习" :
            _schoolHomeworkHint ?? (_homeSchoolPresentationPriority ? null : _manualHomeworkHint) ??
            (school == TimeSpan.Zero || manual == TimeSpan.Zero ? "自习状态待更新" : "自习全屏收起后可恢复");

        // Revoke the action on time even if the next poll is delayed. No extra host request.
        if (_homeRecoveryTarget is not null)
        {
            _homeRecoveryExpiry.Interval = (target == _homeSchoolDisplay ? school : manual)!.Value + TimeSpan.FromMilliseconds(1);
            _homeRecoveryExpiry.Start();
        }
    }

    private async void HomeHomeworkClicked(object sender, RoutedEventArgs e)
    {
        if (_homeHomeworkBusy) return;
        if (_homeRecoveryTarget is not { } display || SchoolStudyPresentationBlocked)
        {
            RefreshHomeHomeworkAction();
            return;
        }
        bool manual = display == _homeManualDisplay;
        if (display.Request(manual) is not { } request)
        {
            RefreshHomeHomeworkAction();
            return;
        }

        _homeHomeworkBusy = true;
        display.Observe(null);
        RefreshHomeHomeworkAction();
        try
        {
            var reply = await ManagementRequestAsync(request);
            if (!_lifetime.IsCancellationRequested && HomePage.IsVisible && reply.Outcome != "Succeeded") HomeMessage.Text = reply.Message;
        }
        catch (Exception error) when (IsManagementError(error))
        {
            if (!_lifetime.IsCancellationRequested && HomePage.IsVisible) HomeMessage.Text = "展示恢复结果待确认，请查看自习状态。";
        }
        finally
        {
            _homeHomeworkBusy = false;
            RefreshHomeHomeworkAction();
        }
    }
}
