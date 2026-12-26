using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private RecordingClient _recording = null!;
    private RecordingWindow? _recordingWindow;
    private AutoRecordingWindow? _autoRecordingWindow;
    private void OpenRecordingPlanClicked(object sender, RoutedEventArgs e) => ShowRecordingPlan();
    private void ShowRecordingPlan() => ShowRecordingWorkspace("Plan");
    private string _recordingTab = "Plan";
    private Func<Task<RecordingEnvironment>> _recordingProbe = RecordingClient.ProbeAsync;
    private void RecordingNavClicked(object sender, RoutedEventArgs e) => ShowRecordingWorkspace(_recording?.State.Active == true ? "Manual" : _recordingTab);
    private void RecordingManualTabClicked(object sender, RoutedEventArgs e) => ShowRecordingWorkspace("Manual");
    private void RecordingPlanTabClicked(object sender, RoutedEventArgs e) => ShowRecordingWorkspace("Plan");
    private void RecordingRecordsTabClicked(object sender, RoutedEventArgs e) => ShowRecordingWorkspace("Records");
    private void HideRecordingWorkspace()
    {
        RecordingWorkspace.Visibility = Visibility.Collapsed;
        RecordingNav.Tag = null;
        _recordingWindow?.ClearPlanSettingsReturn();
    }
    private void ShowRecordingWorkspace(string tab) => ShowRecordingWorkspaceCore(tab, false);
    private void ShowRecordingWorkspaceCore(string tab, bool returningFromSettings)
    {
        if (_recording is null) return;
        _quick?.Collapse(false);
        SelectPage(false); HomePage.Visibility = Visibility.Collapsed;
        RecordingWorkspace.Visibility = Visibility.Visible;
        HomeNav.Tag = null; RecordingNav.Tag = "active"; PageBreadcrumb.Text = "录课";
        _recordingTab = tab;
        RecordingManualTab.Tag = tab == "Manual" ? "active" : null;
        RecordingPlanTab.Tag = tab == "Plan" ? "active" : null;
        RecordingRecordsTab.Tag = tab == "Records" ? "active" : null;
        RecordingManualHost.Visibility = tab == "Manual" ? Visibility.Visible : Visibility.Collapsed;
        RecordingPlanHost.Visibility = tab != "Manual" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "Manual" && _recordingWindow is null)
        {
            _recordingWindow = new RecordingWindow(_recording, _pipe, _recordingProbe) { WorkspaceReturn = () => SelectPage(false) };
            RecordingManualHost.Content = new WorkspacePanel(_recordingWindow, this);
        }
        if (tab != "Manual")
        {
            if (_autoRecordingWindow is null)
            {
                _autoRecordingWindow = new AutoRecordingWindow(_pipe, _recording, ShowRecordingSettingsFromPlan)
                { WorkspaceReturn = () => SelectPage(false) };
                RecordingPlanHost.Content = new WorkspacePanel(_autoRecordingWindow, this);
            }
            _autoRecordingWindow.ShowWorkspaceSection(tab == "Records", returningFromSettings);
        }
        RestoreWindow();
    }
    private void InitializeRecording()
    {
        _recording = new(Dispatcher, _pipe);
        _recording.Changed += RefreshRecording;
        _recording.AutomaticChanged += state => { _quick?.UpdateAutomaticRecording(state, _recording.AutomaticAvailable); RefreshHomeRecordingNext(state); };
        RefreshHomeRecordingNext(_recording.Automatic);
        RefreshRecording(_recording.State);
    }
    private void ConfigureQuickRecording()
    {
        if (_quick is null) return;
        _quick.OpenRecordingResult = ShowRecordingResult;
        _quick.RestoreLesson = entry => _recording.SetAutomaticAsync(RecordingContract.RestoreSkippedLesson,
            expectedOccurrence: entry.SkipReceipt!.Occurrence, reviewedSession: entry.SessionId);
        _quick.ResumeDay = (date, target) => _recording.SetAutomaticAsync(RecordingContract.ResumeSkippedDay,
            expectedOccurrence: target, expectedDate: date);
        _quick.SkipUpcoming = target => _recording.SetAutomaticAsync(RecordingContract.SkipPlannedUpcoming, expectedOccurrence: target);
        _quick.SetRecordingActions(ShowRecording, (action, target, phase) => _ = _recording.SendFromSidebarAsync(action, target, phase),
            ShowRecordingPlan, session => _recording.SetAutomaticAsync("skip-day", reviewedSession: session));
    }
    private void OpenRecordingClicked(object sender, RoutedEventArgs e) => ShowRecordingSettings();
    private void ShowRecording() => ShowRecordingWorkspace("Manual");
    private void ShowRecordingSettings() { ShowRecording(); _recordingWindow?.ShowSettingsPanel(); }
    private void ShowRecordingSettingsFromPlan()
    {
        ShowRecording();
        _recordingWindow?.ShowSettingsPanel(() =>
        {
            ShowRecordingWorkspaceCore("Plan", true);
            _autoRecordingWindow?.RestoreSettingsOrigin();
        });
    }
    private void RefreshRecording(RecordingState state)
    {
        var display = state.Phase == "Saved" && string.IsNullOrWhiteSpace(state.OutputFile)
            ? state with { Phase = "Unconfirmed", Message = "未收到视频位置，请核对保存结果。" } : state;
        var phase = HomeRecordingPresentation.Phase(display.Phase, _recording.StateAvailable);
        HomeRecordingPresentation.ShowMark(HomeRecordingPhaseMark, phase.Mark, phase.Brush);
        RecordingHomeTitle.Text = HomeRecordingPresentation.Title(display, _recording.StateAvailable);
        RecordingHomeStatus.Text = HomeRecordingPresentation.Detail(display, _recording.StateAvailable, includeOwner: display.Phase != "Recording");
        SetTaskEmphasis(RecordingHomeButton, _recording.StateAvailable && state.Active);
        RecordingHomeAction.Text = HomeRecordingPresentation.Action(display, _recording.StateAvailable);
        _quick?.UpdateRecording(state, _recording.StateAvailable, _recording.StopFromSidebar);
    }
    private void HomeRecordingPrimaryClicked(object sender, RoutedEventArgs e)
    {
        if (_recording?.StateAvailable == true && _recording.State.Phase is "Saved" or "Failed" or "Unconfirmed")
            ShowRecordingResult(_recording.State);
        else ShowRecording();
    }
    private void ShowRecordingResult(RecordingState? result)
    {
        ShowRecordingWorkspace("Records");
        _autoRecordingWindow?.SelectRecordingResult(result);
    }
    private void RefreshHomeRecordingNext(AutomaticRecordingState state)
    {
        bool confirmed = _recording.AutomaticAvailable;
        var notice = HomeRecordingPresentation.AutomaticNotice(state, confirmed, _recording.AutomaticRestartNeedsEnable);
        HomeRecordingPresentation.ShowNotice(HomeRecordingNotice, HomeRecordingNoticeTitle, HomeRecordingNoticeDetail, notice);
        HomeRecordingNext.Visibility = notice is null ? Visibility.Visible : Visibility.Collapsed;
        HomeRecordingPlan.Visibility = notice?.NeedsAction == true ? Visibility.Collapsed : Visibility.Visible;
        HomeRecordingNoticeAction.Visibility = notice?.NeedsAction == true ? Visibility.Visible : Visibility.Collapsed;
        var next = notice is null ? HomeRecordingPresentation.ConfirmedNext(state) : null;
        _homeRecordingStart = next?.Start.DateTime;
        ShowHomeSchedule(HomeRecordingNext, notice is null ? HomeRecordingPresentation.Next(state, confirmed) : "", _homeRecordingStart);
        UpdateHomeTimeline();
    }
}
