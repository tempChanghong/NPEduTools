using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ClassroomModeWindow
{
    internal Func<RecordingState?>? ReadRecording { get; init; }
    internal Func<Guid, RecordingExecution?>? ReadExecution { get; set; }
    internal Action? OpenRecordingRecords { get; init; }
    private Guid? _automaticSession, _reviewedRecording;

    private static bool DailyAlreadyMatches(ClassroomModeState? state, string? target, bool running) =>
        !running && target == "Daily" && state is
            { Mode: "Daily", Phase: "Idle", AutomaticPaused: false, Actual: not null, MatchesMode: true };

    private string RecordingSubject(Guid id) =>
        ReadExecution?.Invoke(id)?.Subject is { Length: > 0 } subject ? $"「{subject}」" : "本节课";

    private void TrackRecording(Guid? session)
    {
        _reviewedRecording = session;
        RecordingOutcome.Visibility = Visibility.Collapsed;
    }

    private void RenderRecordingOutcome(RecordingState? state)
    {
        if (_reviewedRecording is not { } id || state is null)
        {
            RecordingOutcome.Visibility = Visibility.Collapsed;
            return;
        }
        // A later class or a manual recording may already own the recorder. Only a matching
        // execution can confirm the result, regardless of whether the mode switch succeeded.
        var entry = ReadExecution?.Invoke(id);
        bool same = state.Control?.SessionId == id;
        string result = entry?.Phase switch
        {
            "Recorded" when !string.IsNullOrWhiteSpace(entry.OutputFile) => "视频已保存",
            "Failed" or "Interrupted" => "录课未完成，请查看录制记录",
            _ when same && state.Phase == "Saving" => "正在保存视频…",
            _ when same && state.Active => "仍在录制",
            "Finalizing" => "正在核实保存结果…",
            _ => "视频保存结果待核实"
        };
        string subject = entry?.Subject is { Length: > 0 } name ? $"「{name}」" : "切换前的自动录课";
        RecordingOutcomeText.Text = $"{subject} · {result}";
        RecordingRecordsButton.Visibility = OpenRecordingRecords is null ? Visibility.Collapsed : Visibility.Visible;
        RecordingOutcome.Visibility = Visibility.Visible;
    }

    private void RecordingRecordsClicked(object sender, RoutedEventArgs e) => OpenRecordingRecords?.Invoke();
}
