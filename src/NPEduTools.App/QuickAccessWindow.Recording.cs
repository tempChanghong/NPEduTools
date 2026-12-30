using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class QuickAccessWindow
{
    private abstract record TaskTarget;
    private sealed record RecordingTarget(RecorderControl Control, string Phase) : TaskTarget
    {
        public bool Matches(RecordingTarget? other) => other is not null && Phase == other.Phase && Control.Matches(other.Control);
    }

    private sealed record RecordingLink(string Caption, bool Records = false, RecordingState? Result = null) : TaskTarget;
    private RecordingLink _recordingLink = new("录课中心");
    internal Action<RecordingState?>? OpenRecordingResult { get; set; }

    private sealed record RecordingPress(Button Button, TaskTarget Target, TouchDevice? Finger, Key Key);
    private RecordingTarget? _recordingTarget, _recordingConfirmation;
    private RecordingPress? _recordingPress;
    private bool _recordingNeedsReview;
    private TouchDevice? RecordingTouch => _recordingPress?.Finger;
    private bool _recordingPressLeft;
    private Action<string, RecorderControl, string>? _recordingAction;

    private void InitializeRecordingControls()
    {
        foreach (var button in new[] { RecordingButton, RecordingPause, RecordingStop, RecordingConfirmStop, RecordingCancelStop, AutomaticSkipNext, UndoUpcoming, StudyReturn })
        {
            button.PreviewTouchDown += (_, e) =>
            {
                e.Handled = true;
                if (BeginRecordingPress(button, e.TouchDevice) && !button.CaptureTouch(e.TouchDevice)) CancelRecordingPress();
            };
            button.PreviewTouchMove += (_, e) =>
            {
                e.Handled = true;
                if (RecordingTouch == e.TouchDevice)
                    _recordingPressLeft |= !ButtonContainsTouchPoint(button, e);
            };
            button.PreviewTouchUp += (_, e) =>
            {
                e.Handled = true;
                if (RecordingTouch == e.TouchDevice) ReleaseRecordingPress(button, ButtonContainsTouchPoint(button, e));
            };
            button.LostTouchCapture += (_, e) =>
            {
                if (RecordingTouch == e.TouchDevice) CancelRecordingPress();
            };
            button.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (!IsPromotedTouch(e) && BeginRecordingPress(button) && !button.CaptureMouse()) CancelRecordingPress();
            };
            button.PreviewMouseMove += (_, e) =>
            {
                if (_recordingPress is { Finger: null, Key: Key.None } press && press.Button == button)
                    _recordingPressLeft |= !new Rect(button.RenderSize).Contains(e.GetPosition(button));
            };
            button.PreviewMouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!IsPromotedTouch(e) && _recordingPress is { Finger: null, Key: Key.None })
                    ReleaseRecordingPress(button, new Rect(button.RenderSize).Contains(e.GetPosition(button)));
            };
            button.LostMouseCapture += (_, _) =>
            {
                if (_recordingPress is { Finger: null, Key: Key.None } press && press.Button == button) CancelRecordingPress();
            };
            button.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Space or Key.Enter)) return;
                e.Handled = true;
                if (!e.IsRepeat) BeginRecordingPress(button, key: e.Key);
            };
            button.PreviewKeyUp += (_, e) =>
            {
                if (e.Key is not (Key.Space or Key.Enter)) return;
                e.Handled = true;
                if (_recordingPress?.Key == e.Key) ReleaseRecordingPress(button, inside: true);
            };
            button.LostKeyboardFocus += (_, _) =>
            {
                if (_recordingPress is { Key: not Key.None } press && press.Button == button) CancelRecordingPress();
            };
        }
        ToolsPage.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange != 0 || e.ViewportWidthChange != 0) CancelRecordingPress();
        };
    }

    private bool BeginRecordingPress(Button button, TouchDevice? finger = null, Key key = Key.None)
    {
        if (_recordingPress is not null || _handleTouch is not null || _drawTouch is not null || _pptTouch is not null ||
            TargetFor(button) is not { } target || !CanActOnTask(button, target)) return false;
        if (key == Key.None && finger is null) button.Focus();
        if (!CanActOnTask(button, target)) return false;
        _recordingPress = new(button, target, finger, key);
        _recordingPressLeft = false;
        return true;
    }

    private void CancelRecordingPress()
    {
        var press = _recordingPress;
        _recordingPress = null;
        if (press?.Finger is { } finger) press.Button.ReleaseTouchCapture(finger);
        else if (press?.Button.IsMouseCaptured == true) press.Button.ReleaseMouseCapture();
    }

    private void ReleaseRecordingPress(Button button, bool inside)
    {
        var press = _recordingPress;
        bool invoke = inside && !_recordingPressLeft && press?.Button == button;
        CancelRecordingPress();
        if (invoke) InvokeTaskButton(button, press!.Target);
    }

    private TaskTarget? TargetFor(Button button)
    {
        if (button == RecordingButton) return _recordingLink;
        if (button == AutomaticSkipNext) return _upcoming;
        if (button == UndoUpcoming) return _undoSkip;
        if (button == StudyReturn) return _studyReturn;
        return _recordingTarget;
    }

    private bool CanActOnTask(Button button, TaskTarget target) =>
        _expanded && CanShowEntry && !_shortcutsSelected && _moveOrigin is null &&
        button.IsVisible && button.IsEnabled &&
        (target is RecordingTarget recording ? recording.Matches(_recordingTarget) : target == TargetFor(button));

    private void InvokeTaskButton(Button button, TaskTarget pressed)
    {
        if (!CanActOnTask(button, pressed)) return;
        if (pressed is UndoTarget undo) { UndoUpcomingAsync(undo); return; }
        if (pressed is UpcomingTarget upcoming) { SkipUpcomingAsync(upcoming); return; }
        if (pressed is ReturnTarget study) { ReturnToStudyAsync(study); return; }
        if (pressed is RecordingLink link)
        {
            Collapse(false);
            if (link.Records && OpenRecordingResult is not null) OpenRecordingResult(link.Result);
            else _openRecording?.Invoke();
            return;
        }
        var target = (RecordingTarget)pressed;
        if (button == RecordingPause)
        {
            _recordingAction?.Invoke(target.Phase == "Paused" ? "resume" : "pause", target.Control, target.Phase);
            return;
        }
        if (button == RecordingStop)
        {
            AutomaticReview.Dismiss();
            _recordingConfirmation = target;
            RecordingConfirmationText.Text = target.Control.Owner == "Automatic" ? "只结束本场，后续安排不变。" : "结束本场录课？";
            RecordingConfirmationText.ToolTip = RecordingConfirmationText.Text;
            RefreshRecordingControlSlot();
            if (IsActive) RecordingCancelStop.Focus();
            return;
        }
        if (!target.Matches(_recordingConfirmation)) return;
        bool stop = button == RecordingConfirmStop;
        DismissRecordingConfirmation(refocus: !stop);
        if (stop) _recordingAction?.Invoke("stop", target.Control, target.Phase);
    }

    private bool DismissRecordingConfirmation(bool refocus)
    {
        if (_recordingConfirmation is null) return false;
        _recordingConfirmation = null;
        CancelRecordingPress();
        RefreshRecordingControlSlot();
        if (refocus && _expanded && IsActive)
        {
            if (RecordingStop.IsVisible && RecordingStop.IsEnabled) RecordingStop.Focus();
            else RecordingButton.Focus();
        }
        return true;
    }

    private void RecordingButtonAction(object sender)
    {
        if (sender is Button button && TargetFor(button) is { } target) InvokeTaskButton(button, target);
    }

    private void RecordingPauseClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);
    private void RecordingStopClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);
    private void RecordingConfirmStopClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);
    private void RecordingCancelStopClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);

    public void UpdateRecording(RecordingState state, bool stateAvailable = true) => UpdateRecording(state, stateAvailable, null);

    internal void UpdateRecording(RecordingState state, bool stateAvailable, SidebarStop? stop)
    {
        SidebarStopPhase? result = stop is { } operation &&
            (operation.Target.Matches(state.Control) || state.Control is null && operation.Phase == SidebarStopPhase.Unconfirmed)
            ? operation.Phase : null;
        if (!stateAvailable && result == SidebarStopPhase.Saving) result = SidebarStopPhase.Unconfirmed;
        _currentRecording = stateAvailable ? state : null;
        RefreshSkipDay();
        bool active = stateAvailable && state.Active;
        var next = active && !state.Busy && state.Control is { } control && result != SidebarStopPhase.Requesting
            ? new RecordingTarget(control, state.Phase) : null;
        bool targetChanged = _recordingTarget is null ? next is not null : !_recordingTarget.Matches(next);
        _recordingTarget = next;
        bool missingFile = stateAvailable && state.Phase == "Saved" && string.IsNullOrWhiteSpace(state.OutputFile);
        bool review = result == SidebarStopPhase.Unconfirmed || missingFile || state.Phase == "Unconfirmed" ||
            !stateAvailable && state.Active;
        var link = !stateAvailable || review && active ? new RecordingLink("核对状态") :
            review ? new RecordingLink("核对状态", true) :
            state.Phase switch
            {
                "Saved" => new RecordingLink("查看本场", true, state),
                "Failed" => new RecordingLink("查看原因", true, state),
                _ => new RecordingLink(active ? "管理录课" : "录课中心")
            };
        if (_recordingLink != link)
        {
            if (_recordingPress?.Button == RecordingButton) CancelRecordingPress();
            _recordingLink = link;
            RecordingButton.Content = link.Caption;
        }
        if (_recordingTask != active || _recordingNeedsReview != review)
        {
            _recordingTask = active; _recordingNeedsReview = review; _taskOrderDirty = true;
        }
        RefreshTaskOrder();

        var phase = HomeRecordingPresentation.Phase(state.Phase, stateAvailable);
        if (review)
        {
            // A lost stop reply does not override a fresh live report for the same session.
            bool stillLive = active && state.Control is not null && state.Phase is "Recording" or "Paused";
            phase = (stillLive ? phase.Text : "待核对", "?", "TeacherWarningBrush");
        }
        else if (result == SidebarStopPhase.Requesting)
            phase = ("停止中", "…", "TeacherProgressBrush");
        HomeRecordingPresentation.ShowMark(QuickRecordingPhaseMark, phase.Mark, phase.Brush);
        UpdateHandleRecording(phase, active || review || result == SidebarStopPhase.Requesting,
            stateAvailable && state.Phase is "Saved" or "Failed");
        RecordingStatus.SetResourceReference(TextBlock.ForegroundProperty, review ? "TeacherWarningBrush" : "TeacherMutedBrush");
        bool showOwner = active && state.Control is { Owner: "Manual" or "Automatic" };
        RecordingTitle.Text = showOwner ? HomeRecordingPresentation.Owner(state) : "录课";
        RecordingLiveMark.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        RecordingStatus.Text = missingFile && result is null ? "未收到视频位置，请核对保存结果" : result switch
        {
            SidebarStopPhase.Requesting => "正在请求停止本场…",
            SidebarStopPhase.Saving => "正在保存本场录课…",
            SidebarStopPhase.Saved => "本场录课已保存",
            SidebarStopPhase.Failed => "本场录课未完成",
            SidebarStopPhase.Unconfirmed when active && state.Control is not null && state.Phase == "Recording" => "本场仍在录制",
            SidebarStopPhase.Unconfirmed when active && state.Control is not null && state.Phase == "Paused" => "本场已暂停，尚未停止",
            SidebarStopPhase.Unconfirmed => "暂时无法确认录课是否已停止",
            SidebarStopPhase.Rejected => "本次停止未获准",
            _ => HomeRecordingPresentation.Detail(state, stateAvailable, includeOwner: !showOwner)
        };
        RecordingDeadline.Text = active && state.Control is { Owner: "Automatic", HardDeadline: > 0 } automatic
            ? $"最多还能录制 {TimeSpan.FromSeconds(Math.Max(0, RecorderDeadline.SecondsUntil(automatic.HardDeadline))):hh\\:mm\\:ss}" : "";
        RecordingDeadline.Visibility = RecordingDeadline.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        bool failed = result is SidebarStopPhase.Rejected or SidebarStopPhase.Failed ||
            (result is null && stateAvailable && state.Phase == "Failed");
        RecordingProblem.Text = failed && !string.IsNullOrWhiteSpace(state.Error) ? state.Error : "";
        RecordingProblem.Visibility = RecordingProblem.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RecordingStatus.ToolTip = RecordingStatus.Text;
        RecordingPause.Content = state.Phase == "Paused" ? "继续" : "暂停";
        RecordingPause.IsEnabled = RecordingStop.IsEnabled = next is not null;

        if (targetChanged)
        {
            CancelRecordingPress();
            DismissRecordingConfirmation(refocus: RecordingStopConfirmation.IsKeyboardFocusWithin);
        }
        RefreshRecordingControlSlot();
    }

    private (string Text, string Mark, string Brush)? _handleRecording;
    private long? _handleResultAt;

    private void UpdateHandleRecording((string Text, string Mark, string Brush) phase, bool ongoing, bool finished)
    {
        // The Host repeats the last result on every poll, including at startup.
        // Only acknowledge a transition we saw, and never restart its timeout on a repeat.
        if (ongoing) _handleResultAt = null;
        else if (finished && _handleRecording is not null)
            _handleResultAt ??= Stopwatch.GetTimestamp();
        else
        {
            ClearHandleRecording();
            return;
        }
        if (_handleRecording == phase) return;
        _handleRecording = phase;
        HandleLogo.Visibility = RailModeText.Visibility = Visibility.Collapsed;
        HandleRecordingMark.Visibility = HandleRecordingText.Visibility = Visibility.Visible;
        HomeRecordingPresentation.ShowMark(HandleRecordingMark, phase.Mark, phase.Brush);
        HandleRecordingText.Text = phase.Text;
        RefreshHandleLabel();
        RefreshHandleOpacity();
    }

    private void ClearHandleRecording()
    {
        if (_handleRecording is null) return;
        _handleRecording = null;
        _handleResultAt = null;
        HandleRecordingMark.Visibility = HandleRecordingText.Visibility = Visibility.Collapsed;
        HandleLogo.Visibility = RailModeText.Visibility = Visibility.Visible;
        RefreshHandleLabel();
        RefreshHandleOpacity();
    }

    private void RefreshRecordingControlSlot()
    {
        if (!_expanded) _recordingControlSlot = _recordingTask;
        bool confirming = _recordingConfirmation is not null;
        RefreshUpcoming();
        RecordingActionSlot.Visibility = _recordingControlSlot ? Visibility.Visible : Visibility.Collapsed;
        RecordingControls.Visibility = !_recordingControlSlot ? Visibility.Collapsed :
            _recordingTask && !confirming ? Visibility.Visible : Visibility.Hidden;
        RecordingStatus.Visibility = confirming ? Visibility.Hidden : Visibility.Visible;
        RecordingConfirmationText.Visibility = RecordingStopConfirmation.Visibility = confirming ? Visibility.Visible : Visibility.Collapsed;
    }
}
