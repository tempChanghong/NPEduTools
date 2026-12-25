using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private RemoteExamStatus? _remoteExamState;
    private RemoteClassroomMode _remoteExamMode;
    private bool _remoteExamBusy, _returningToExam, _preflightPassed;
    private long? _remoteExamReadGeneration;
    private long _remoteExamUiGeneration;
    private sealed record PauseInspection(long Revision, Guid Operation, Guid Epoch, Guid Consent, string? Binding, string? Scope);
    private PauseInspection? _inspectedPause;

    private static PauseInspection? PauseIdentity(RemoteExamStatus? state) =>
        state is { AutomaticPaused: true, StorageError: null, PauseOperationId: { } id } && id != Guid.Empty
            ? new(state.RuntimeRevision, id, state.Policy.ControlEpoch, state.Policy.ConsentId, state.Policy.Binding, state.Policy.Scope)
            : null;

    private void RemoteExamClassroomClicked(object sender, RoutedEventArgs e)
    {
        if (!_remoteExamBusy) ShowClassroomModeFrom(RemoteExamOpenClassroom, () => _ = ReturnToRemoteExamAsync());
    }

    private async Task ReturnToRemoteExamAsync()
    {
        RemoteExamSettings.IsExpanded = true;
        // Supersede a poll started before navigation. Returning is a status read, never an inspection or command.
        long generation = ++_remoteExamUiGeneration;
        _returningToExam = true;
        UpdateRemoteExamControls();
        try { await RefreshRemoteExamAsync(); }
        finally
        {
            if (generation == _remoteExamUiGeneration)
            {
                _returningToExam = false;
                UpdateRemoteExamControls();
            }
        }
    }

    private async Task RefreshRemoteExamAsync()
    {
        if (_remoteExamBusy || _remoteExamReadGeneration == _remoteExamUiGeneration || _lifetime.IsCancellationRequested) return;
        long generation = _remoteExamUiGeneration;
        _remoteExamReadGeneration = generation;
        try
        {
            var reply = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "remoteexam.status"));
            if (!_remoteExamBusy && generation == _remoteExamUiGeneration)
                ApplyRemoteExam(reply is { Outcome: "Succeeded", ErrorCode: null } ? reply.RemoteExam : null, reply.ClassroomMode);
        }
        catch (Exception e) when (IsManagementError(e))
        { if (!_remoteExamBusy && generation == _remoteExamUiGeneration) ApplyRemoteExam(null, null); }
        finally { if (_remoteExamReadGeneration == generation) _remoteExamReadGeneration = null; }
    }

    private void ApplyRemoteExam(RemoteExamStatus? state, ClassroomModeState? classroom)
    {
        var prior = _remoteExamState;
        _remoteExamState = state;
        _remoteExamMode = RemoteExamPresentation.Mode(state is null ? null : classroom);
        if (_inspectedPause is not null && _inspectedPause != PauseIdentity(state))
        {
            _inspectedPause = null;
            ReportPauseInvalidation();
        }
        else if (!_remoteExamBusy && (prior?.Policy.Binding != state?.Policy.Binding || prior?.Policy.Scope != state?.Policy.Scope ||
            prior?.Policy.ControlEpoch != state?.Policy.ControlEpoch || prior?.Policy.ConsentId != state?.Policy.ConsentId ||
            prior?.RuntimeRevision != state?.RuntimeRevision || prior?.StorageError != state?.StorageError ||
            prior?.AutomaticPaused != state?.AutomaticPaused || prior?.PauseOperationId != state?.PauseOperationId))
        {
            // Feedback and copyable diagnostics belong to the previous school or pause.
            _preflightPassed = false;
            RemoteExamFeedbackPanel.Visibility = RemoteExamCheckDetailsPanel.Visibility = Visibility.Collapsed;
            RemoteExamCheckDetailsPanel.IsExpanded = false;
            RemoteExamCheckDetails.Text = RemoteExamCheckMessage.Text = RemoteExamReason.Text = RemoteExamNextStep.Text = "";
        }
        RemoteExamBinding.Text = state is null ? "学校信息待确认" : state.Policy.Binding ?? "尚未绑定学校";
        ExamPlanPolicyMessage.Text = state?.PlanPolicy?.Message ?? "后台尚未提供考试方案通道。";
        RemoteExamPolicyMessage.Text = state?.Policy.Message ?? "后台未连接，无法读取本机许可。";
        RemoteExamRuntimeMessage.Text = RemoteExamPresentation.Runtime(state);
        RemoteExamRuntimeMessage.SetResourceReference(ForegroundProperty, state switch
        {
            { StorageError: not null } => "TeacherErrorBrush",
            null or { AutomaticPaused: true } => "TeacherWarningBrush",
            _ => "TeacherTextBrush"
        });
        RemoteExamRuntimeDetails.Text = RemoteExamPresentation.RuntimeDetails(state);
        RemoteExamRuntimeDetailsPanel.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        RemoteExamHistory.ShowHistory(state?.History);
        UpdateRemoteExamControls();
    }

    private void ReportPauseInvalidation() => ShowRemoteExamFeedback(
        _remoteExamState is not { StorageError: null }
            ? new("暂停状态待确认", "请在连接和记录恢复后重新核实。", "", "")
            : new("暂停状态已变化", "请重新检查本机环境。", "", ""));

    private void ShowRemoteExamFeedback(RemoteExamFeedback feedback)
    {
        RemoteExamFeedbackPanel.Visibility = Visibility.Visible;
        RemoteExamCheckMessage.Text = feedback.Title;
        RemoteExamReason.Text = feedback.Message;
        RemoteExamReason.Visibility = feedback.Message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RemoteExamNextStep.Text = feedback.NextAction;
        RemoteExamNextStep.Visibility = feedback.NextAction.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RemoteExamCheckDetails.Text = feedback.Details;
        RemoteExamCheckDetailsPanel.IsExpanded = false;
        RemoteExamCheckDetailsPanel.Visibility = feedback.Details.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateRemoteExamControls()
    {
        bool inspected = _inspectedPause is not null && _inspectedPause == PauseIdentity(_remoteExamState);
        bool available = !_remoteExamBusy && !_returningToExam;
        bool checkMode = _remoteExamMode == RemoteClassroomMode.Exam ||
            inspected && _remoteExamMode == RemoteClassroomMode.Unverified;
        RemoteExamModeText.Text = _returningToExam ? "正在更新课堂模式…" : _remoteExamMode switch
        {
            RemoteClassroomMode.Daily => "课堂模式 · 日常",
            RemoteClassroomMode.Exam => "课堂模式 · 考试",
            _ => "课堂模式待核对"
        };
        RemoteExamOpenClassroom.IsEnabled = !_remoteExamBusy;
        RemoteExamOpenClassroom.SetResourceReference(StyleProperty, checkMode ? "TeacherPrimary" : "TeacherQuiet");
        RemoteExamCheckButton.IsEnabled = available;
        RemoteExamCheckButton.Content = inspected || _preflightPassed ? "重新检查" : "检查本机环境";
        RemoteExamCheckButton.SetResourceReference(StyleProperty,
            checkMode || inspected || _preflightPassed ? "TeacherButton" : "TeacherPrimary");
        RemoteExamEndButton.IsEnabled = available && inspected;
        RemoteExamEndButton.SetResourceReference(StyleProperty, inspected && !checkMode ? "TeacherPrimary" : "TeacherButton");
        RemoteExamEndButton.Visibility = _remoteExamState?.AutomaticPaused == true ? Visibility.Visible : Visibility.Collapsed;
        RemoteExamGuidance.Text = _returningToExam ? "正在更新录课暂停状态…" :
            RemoteExamPresentation.Guidance(_remoteExamState, inspected, _remoteExamMode);
        RemotePauseReview.Revalidate();
    }

    private void RemoteExamEndClicked(object sender, RoutedEventArgs e)
    {
        if (!RemoteExamEndButton.IsEnabled || _inspectedPause is not { } pause) return;

        var mode = _remoteExamMode;
        bool Current() => !_lifetime.IsCancellationRequested && RemoteExamEndButton.IsEnabled &&
            _inspectedPause == pause && PauseIdentity(_remoteExamState) == pause && mode == _remoteExamMode;
        void Invalidated()
        {
            if (_inspectedPause == pause && mode != _remoteExamMode)
                ShowRemoteExamFeedback(new("课堂模式已变化", "请核对当前模式后再确认。", "", ""));
            else ReportPauseInvalidation();
        }
        RemotePauseReview.Open(RemoteExamEndButton, RemoteExamOverview,
            new("解除本次自动录课暂停", pause.Binding ?? "本机保留的远程暂停",
                "仅解除本次自动录课暂停。软件运行状态、Windows 自启动和历史记录保持不变。",
                RemoteExamPresentation.PauseNotice(mode),
                "确认解除暂停"),
            Current, Invalidated,
            () => SendRemoteExamAsync(new("end-local", pause.Revision, OperationId: pause.Operation)));
    }

    private async Task SendRemoteExamAsync(RemoteExamCommand command)
    {
        _remoteExamUiGeneration++;
        _remoteExamBusy = true;
        _inspectedPause = null;
        UpdateRemoteExamControls();
        ShowRemoteExamFeedback(new("正在解除本次录课暂停…", "", "", ""));
        try
        {
            var reply = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "remoteexam.command", RemoteExam: command));
            ApplyRemoteExam(reply.RemoteExam, reply.ClassroomMode);
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(reply, RemoteExamLocalAction.EndPause));
        }
        catch (Exception e) when (IsManagementError(e))
        {
            ApplyRemoteExam(null, null);
            ShowRemoteExamFeedback(new("操作结果待核实", "后台尚未确认是否已解除暂停。",
                "等待状态刷新并核实结果；此处不会自动重发操作。", ""));
        }
        finally { _remoteExamBusy = false; UpdateRemoteExamControls(); }
    }

    private async void RemoteExamCheckClicked(object sender, RoutedEventArgs e)
    {
        if (!RemoteExamCheckButton.IsEnabled) return;
        var requestedPause = PauseIdentity(_remoteExamState);
        bool inspecting = _remoteExamState?.AutomaticPaused == true;
        _remoteExamUiGeneration++;
        _remoteExamBusy = true;
        _preflightPassed = false;
        _inspectedPause = null;
        UpdateRemoteExamControls();
        ShowRemoteExamFeedback(new("正在检查本机环境…", "", "", ""));
        try
        {
            var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(),
                inspecting ? "remoteexam.inspect" : "remoteexam.preflight"));
            ApplyRemoteExam(response.RemoteExam, response.ClassroomMode);
            if (response is { Outcome: "Succeeded", ErrorCode: null, RemoteExam.StorageError: null })
            {
                if (inspecting && response.RemoteExam.AutomaticPaused && PauseIdentity(response.RemoteExam) is null)
                {
                    ShowRemoteExamFeedback(new("暂停记录不完整", "暂时无法解除本次暂停。", "", ""));
                    return;
                }
                if (requestedPause != PauseIdentity(response.RemoteExam) || inspecting != response.RemoteExam.AutomaticPaused)
                {
                    ReportPauseInvalidation();
                    return;
                }
                _inspectedPause = requestedPause;
                _preflightPassed = !inspecting;
            }
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(response,
                inspecting ? RemoteExamLocalAction.InspectCurrent : RemoteExamLocalAction.CheckEnvironment));
        }
        catch (Exception error) when (IsManagementError(error))
        {
            ApplyRemoteExam(null, null);
            ShowRemoteExamFeedback(new("检查结果未读取", "", "", ""));
        }
        finally { _remoteExamBusy = false; UpdateRemoteExamControls(); }
    }
}
