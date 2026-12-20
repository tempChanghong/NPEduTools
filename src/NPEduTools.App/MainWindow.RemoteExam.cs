using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private RemoteExamStatus? _remoteExamState;
    private bool _remoteExamBusy, _remoteExamReading;
    private long _remoteExamUiGeneration;
    private sealed record PauseInspection(long Revision, Guid Operation, Guid Epoch, Guid Consent, string? Binding);
    private PauseInspection? _inspectedPause;

    private static PauseInspection? PauseIdentity(RemoteExamStatus? state) =>
        state is { AutomaticPaused: true, StorageError: null, PauseOperationId: { } id } && id != Guid.Empty
            ? new(state.RuntimeRevision, id, state.Policy.ControlEpoch, state.Policy.ConsentId, state.Policy.Binding)
            : null;

    private async Task RefreshRemoteExamAsync()
    {
        if (_remoteExamBusy || _remoteExamReading || _lifetime.IsCancellationRequested) return;
        _remoteExamReading = true;
        long generation = _remoteExamUiGeneration;
        try
        {
            var reply = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "remoteexam.status"));
            if (!_remoteExamBusy && generation == _remoteExamUiGeneration) ApplyRemoteExam(reply.RemoteExam);
        }
        catch (Exception e) when (IsManagementError(e))
        { if (!_remoteExamBusy && generation == _remoteExamUiGeneration) ApplyRemoteExam(null); }
        finally { _remoteExamReading = false; }
    }

    private void ApplyRemoteExam(RemoteExamStatus? state)
    {
        var prior = _remoteExamState;
        _remoteExamState = state;
        if (_inspectedPause is not null && _inspectedPause != PauseIdentity(state))
        {
            _inspectedPause = null;
            ReportPauseInvalidation();
        }
        else if (!_remoteExamBusy && (prior?.Policy.Binding != state?.Policy.Binding ||
            prior?.Policy.ControlEpoch != state?.Policy.ControlEpoch || prior?.Policy.ConsentId != state?.Policy.ConsentId ||
            prior?.RuntimeRevision != state?.RuntimeRevision || prior?.StorageError != state?.StorageError ||
            prior?.AutomaticPaused != state?.AutomaticPaused || prior?.PauseOperationId != state?.PauseOperationId))
        {
            // Feedback and copyable diagnostics belong to the previous school or pause.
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
        RemoteExamCheckButton.Content = state?.AutomaticPaused == true ? "核实当前考试状态" : "检查考试环境";
        UpdateRemoteExamControls();
    }

    private void ReportPauseInvalidation() => ShowRemoteExamFeedback(
        _remoteExamState is not { StorageError: null }
            ? new("暂停状态待确认", "请在连接和记录恢复后重新核实。", "", "")
            : new("暂停状态已变化", "请重新核实当前考试状态。", "", ""));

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
        RemoteExamCheckButton.IsEnabled = !_remoteExamBusy;
        RemoteExamEndButton.IsEnabled = !_remoteExamBusy && _inspectedPause is not null &&
            _inspectedPause == PauseIdentity(_remoteExamState);
        RemoteExamEndButton.Visibility = _remoteExamState?.AutomaticPaused == true ? Visibility.Visible : Visibility.Collapsed;
        RemoteExamGuidance.Text = RemoteExamPresentation.Guidance(_remoteExamState, RemoteExamEndButton.IsEnabled);
        RemotePauseReview.Revalidate();
    }

    private void RemoteExamEndClicked(object sender, RoutedEventArgs e)
    {
        if (!RemoteExamEndButton.IsEnabled || _inspectedPause is not { } pause) return;

        bool Current() => !_lifetime.IsCancellationRequested && RemoteExamEndButton.IsEnabled &&
            _inspectedPause == pause && PauseIdentity(_remoteExamState) == pause;
        RemotePauseReview.Open(RemoteExamEndButton, RemoteExamOverview,
            new("解除本次自动录课暂停", pause.Binding ?? "本机保留的远程暂停",
                "仅解除本次自动录课暂停。软件运行状态、Windows 自启动和历史记录保持不变。",
                "请先在「课堂模式」切回日常。若切换未完成，请先恢复切换前设置并检查软件。原计划仍启用且条件满足时，当前课时可能立即开始录制。",
                "确认解除暂停"),
            Current, ReportPauseInvalidation,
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
            ApplyRemoteExam(reply.RemoteExam);
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(reply, RemoteExamLocalAction.EndPause));
        }
        catch (Exception e) when (IsManagementError(e))
        {
            ApplyRemoteExam(null);
            ShowRemoteExamFeedback(new("操作结果待核实", "后台尚未确认是否已解除暂停。",
                "等待状态刷新并核实结果；此处不会自动重发操作。", ""));
        }
        finally { _remoteExamBusy = false; UpdateRemoteExamControls(); }
    }

    private async void RemoteExamCheckClicked(object sender, RoutedEventArgs e)
    {
        if (!RemoteExamCheckButton.IsEnabled) return;
        _remoteExamUiGeneration++;
        _remoteExamBusy = true;
        _inspectedPause = null;
        UpdateRemoteExamControls();
        bool inspecting = _remoteExamState?.AutomaticPaused == true;
        ShowRemoteExamFeedback(new(inspecting ? "正在核实当前考试状态…" : "正在检查本机考试环境…", "", "", ""));
        try
        {
            var response = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(),
                inspecting ? "remoteexam.inspect" : "remoteexam.preflight"));
            if (inspecting && response is { Outcome: "Succeeded", ErrorCode: null })
                _inspectedPause = PauseIdentity(response.RemoteExam);
            ApplyRemoteExam(response.RemoteExam);
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(response,
                inspecting ? RemoteExamLocalAction.InspectCurrent : RemoteExamLocalAction.CheckEnvironment));
        }
        catch (Exception error) when (IsManagementError(error))
        {
            ApplyRemoteExam(null);
            ShowRemoteExamFeedback(new("检查结果未读取", "", "", ""));
        }
        finally { _remoteExamBusy = false; UpdateRemoteExamControls(); }
    }
}
