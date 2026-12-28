using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal sealed record QuickStudyReturn(StudyHideCommand Display, Guid? ManualSession, bool UntilStart = false);

public partial class QuickAccessWindow
{
    private sealed record UpcomingTarget(Guid Owner, UpcomingRecording Lesson) : TaskTarget;
    private sealed record UndoTarget(Guid Owner, RecordingExecution Entry, UpcomingRecording Lesson) : TaskTarget;
    private AutomaticRecordingState? _automaticSnapshot;
    private UndoTarget? _undoSkip;
    internal Func<RecordingExecution, Task>? RestoreLesson { get; set; }
    internal Func<DateOnly, string, Task>? ResumeDay { get; set; }
    private sealed record ReturnTarget(QuickStudyReturn Study) : TaskTarget;

    internal Func<string, Task>? SkipUpcoming { get; set; }
    internal Func<QuickStudyReturn, Task<string?>>? ReturnStudy { get; set; }
    private UpcomingTarget? _upcoming, _skipped;
    private ReturnTarget? _studyReturn;
    private long _studyReadAt;
    private bool _returnPending;
    private long? _skipReceiptAt;
    private bool CanUndo => _skipReceiptAt is { } at && Stopwatch.GetElapsedTime(at).TotalSeconds < 6;
    private bool SkipCoolingDown => _skipReceiptAt is { } at && Stopwatch.GetElapsedTime(at).TotalSeconds < 1.5;

    private DateOnly? _reviewSchoolDate;
    private void UpdateUpcoming(AutomaticRecordingState state, bool available)
    {
        var date = available ? state.Ledger?.SchoolDate : null;
        if (_reviewSchoolDate != date && AutomaticReview.IsVisible)
        {
            AutomaticReview.Dismiss(restoreFocus: true);
            SkipFeedback("学校日期已变化，请重新确认。");
        }
        _reviewSchoolDate = date;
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
        if (_undoSkip is { } undo && (!CanUndo || _automaticSnapshot is not { Enabled: true, SuspendedByMode: false } state ||
            state.ClientId != undo.Owner || state.SkipDate == undo.Entry.Date || !state.Recent.Contains(undo.Entry)))
            _undoSkip = null;
        if (_undoSkip is null && _recordingPress?.Button == UndoUpcoming) CancelRecordingPress();
        UndoUpcoming.Visibility = _undoSkip is null ? Visibility.Collapsed : Visibility.Visible;
        UndoUpcoming.IsEnabled = _undoSkip is not null && !_skipPending && _currentRecording is not null && _recordingConfirmation is null;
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
        _undoSkip = null;
        _skipPending = true;
        RefreshSkipDay();
        var lesson = target.Lesson;
        UpcomingMessage($"正在跳过 {lesson.Start:HH:mm} · {lesson.Subject}…", "TeacherMutedBrush");
        try
        {
            await SkipUpcoming(lesson.SkipTarget!);
            _skipped = target;
            if (RestoreLesson is not null && _automaticSnapshot is { } state && state.ClientId == target.Owner &&
                state.Recent.FirstOrDefault(e => e.Phase == "Skipped" && e.SkipReceipt?.Occurrence == lesson.SkipTarget &&
                    e.Date == DateOnly.FromDateTime(lesson.Start.Date)) is { } entry)
            {
                _undoSkip = new(target.Owner, entry, lesson);
                AutomationProperties.SetName(UndoUpcoming, $"撤销跳过 {lesson.Start:HH:mm} 的{lesson.Subject}");
            }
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

    private async void UndoUpcomingAsync(UndoTarget target)
    {
        if (!CanUndo) { RefreshUpcoming(); return; }
        if (_skipPending || RestoreLesson is null || AutomaticReview.IsVisible || _undoSkip != target) return;
        _skipPending = true;
        _skipReceiptAt = null;
        _undoSkip = null;
        RefreshSkipDay();
        UpcomingMessage("正在恢复这节课…", "TeacherMutedBrush");
        try
        {
            await RestoreLesson(target.Entry);
            var lesson = target.Lesson;
            _skipped = null;
            UpcomingMessage($"已恢复 {lesson.Start:HH:mm} · {lesson.Subject}", "TeacherSuccessBrush");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            UpcomingMessage(error is InvalidOperationException ? error.Message : "无法确认恢复结果，请核对自动录课计划。", "TeacherWarningBrush");
        }
        finally
        {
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
        if (_skipReceiptAt is null) return;
        if (!CanUndo)
        {
            _skipReceiptAt = null;
            _undoSkip = null;
            UpcomingMessage("", "TeacherMutedBrush");
        }
        RefreshSkipDay();
    }
}
