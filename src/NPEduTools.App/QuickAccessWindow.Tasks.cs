using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal sealed record QuickStudyReturn(StudyHideCommand Display, Guid? ManualSession);

public partial class QuickAccessWindow
{
    private sealed record UpcomingTarget(Guid Owner, UpcomingRecording Lesson) : TaskTarget;
    private sealed record ReturnTarget(QuickStudyReturn Study) : TaskTarget;

    internal Func<string, Task>? SkipUpcoming { get; set; }
    internal Func<QuickStudyReturn, Task<string?>>? ReturnStudy { get; set; }
    private UpcomingTarget? _upcoming, _skipped;
    private ReturnTarget? _studyReturn;
    private long _studyReadAt;
    private bool _returnPending;
    private long? _skipReceiptAt;
    private bool SkipCoolingDown => _skipReceiptAt is { } at && Stopwatch.GetElapsedTime(at).TotalSeconds < 1.5;

    private void UpdateUpcoming(AutomaticRecordingState state, bool available)
    {
        var next = available ? HomeRecordingPresentation.ConfirmedNext(state) : null;
        UpcomingTarget? target = next is not null && RecordingContract.IsUpcomingTarget(next.SkipTarget)
            ? new(state.ClientId, next) : null;
        if (target == _upcoming) return;
        if (_recordingPress?.Button == AutomaticSkipNext) CancelRecordingPress();
        _upcoming = target;
        if (target is null || next is null) return;
        UpcomingStart.Text = $"下一节 · {next.Start:M月d日 HH:mm}";
        UpcomingSubject.Text = next.Subject;
        UpcomingLesson.ToolTip = HomeRecordingPresentation.UpcomingTime(next);
        AutomationProperties.SetName(AutomaticSkipNext, $"跳过下一节录课，{next.Start:M月d日 HH:mm}，{next.Subject}");
    }

    private void RefreshUpcoming()
    {
        bool show = _upcoming is not null && _upcoming != _skipped && _currentRecording is not null && SkipUpcoming is not null;
        if (!show && _recordingPress?.Button == AutomaticSkipNext) CancelRecordingPress();
        UpcomingRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AutomaticSkipNext.IsEnabled = show && !_skipPending && !SkipCoolingDown && _recordingConfirmation is null;
    }

    private void UpcomingMessage(string text, string brush)
    {
        UpcomingFeedback.Text = text;
        UpcomingFeedback.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brush);
        UpcomingFeedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AutomaticSkipNextClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);

    private async void SkipUpcomingAsync(UpcomingTarget target)
    {
        if (_skipPending || SkipUpcoming is null || SkipCoolingDown || AutomaticReview.IsVisible) return;
        _skipReceiptAt = null;
        _skipPending = true;
        RefreshSkipDay();
        var lesson = target.Lesson;
        UpcomingMessage($"正在跳过 {lesson.Start:HH:mm} · {lesson.Subject}…", "TeacherMutedBrush");
        try
        {
            await SkipUpcoming(lesson.SkipTarget!);
            _skipped = target;
            UpcomingMessage($"已跳过 {lesson.Start:M月d日 HH:mm} · {lesson.Subject}", "TeacherSuccessBrush");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            UpcomingMessage(e is InvalidOperationException ? e.Message : "无法确认是否已跳过，请查看自动录课计划。", "TeacherWarningBrush");
        }
        finally
        {
            // A fast host reply can put another valid lesson beneath the same finger.
            _skipReceiptAt = Stopwatch.GetTimestamp();
            _skipPending = false;
            RefreshSkipDay();
        }
    }

    internal void UpdateStudyReturn(QuickStudyReturn? current, long readAt)
    {
        if (current is not null && Stopwatch.GetElapsedTime(readAt) >= TimeSpan.FromSeconds(1.5))
        {
            if (_returnPending) return;
            current = null;
        }
        _studyReadAt = readAt;
        if (current == _studyReturn?.Study) return;
        // A changed study row may also move recording controls below the contact.
        CancelRecordingPress();
        _studyReturn = current is null ? null : new(current);
        StudyReturnMessage.Visibility = Visibility.Collapsed;
        StudyReturn.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
        StudyReturn.IsEnabled = current is not null && !_returnPending;
        RefreshStudyNextSlot();
    }

    private bool FreshStudyRead => Stopwatch.GetElapsedTime(_studyReadAt) < TimeSpan.FromSeconds(1.5);

    internal bool CanReturnToStudy(QuickStudyReturn target) =>
        _expanded && CanShowEntry && !_shortcutsSelected && _moveOrigin is null && StudyReturn.IsVisible &&
        _studyReturn?.Study == target && (_returnPending || FreshStudyRead);

    private void StudyReturnClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);

    private async void ReturnToStudyAsync(ReturnTarget target)
    {
        if (_returnPending || ReturnStudy is null || !CanReturnToStudy(target.Study)) return;
        _returnPending = true;
        StudyReturn.IsEnabled = false;
        StudyReturnMessage.Visibility = Visibility.Collapsed;
        StudyReturn.Content = "正在返回…";
        try
        {
            string? error = await ReturnStudy(target.Study);
            if (_studyReturn != target) return;
            if (error is null)
            {
                UpdateStudyReturn(null, 0);
                if (_expanded && !_shortcutsSelected) Collapse(false);
            }
            else
            {
                StudyReturnMessage.Text = error;
                StudyReturnMessage.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_studyReturn == target)
            {
                StudyReturnMessage.Text = "暂时无法返回，请稍后重试。";
                StudyReturnMessage.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _returnPending = false;
            StudyReturn.Content = "回到自习展示";
            StudyReturn.IsEnabled = _studyReturn is not null;
        }
    }

    private void ExpireQuickActions()
    {
        if (!_returnPending && _studyReturn is not null && !FreshStudyRead) UpdateStudyReturn(null, 0);
        if (_skipReceiptAt is not { } at) return;
        var age = Stopwatch.GetElapsedTime(at);
        if (age.TotalSeconds >= 6)
        {
            _skipReceiptAt = null;
            UpcomingMessage("", "TeacherMutedBrush");
        }
        RefreshSkipDay();
    }
}
