using System.Windows;

namespace NPEduTools.App;

public partial class MainWindow
{
    private void UpdateStudyHome(NPEduTools.Contracts.StudyHostState? state)
    {
        _workspaceSchool = state;
        RefreshToday();
        string summary = StudySchedulePresentation.Next(state, out var next, includeLabel: false);
        _homeStudyStart = next?.Start.DateTime;
        ShowHomeSchedule(StudyHomeNext, summary, _homeStudyStart);
        UpdateHomeTimeline();
        RefreshWorkspaceHome();
    }
    private NoiseWindow? _noiseWindow;
    private StudyMonitoringWindow? _studyMonitoringWindow;
    private void OpenStudyMonitoringClicked(object sender, RoutedEventArgs e) => ShowStudyWorkspace("School");
    private void OpenNoiseClicked(object sender, RoutedEventArgs e) => ShowStudyWorkspace("Manual");
}
