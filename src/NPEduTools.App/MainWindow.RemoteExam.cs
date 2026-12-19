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
        _remoteExamState = state;
        if (_inspectedPause is not null && _inspectedPause != PauseIdentity(state))
        {
            _inspectedPause = null;
            ShowRemoteExamFeedback(new("暂停状态已变化", "请重新核实当前考试状态。", "", ""));
        }
        RemoteExamBinding.Text = state?.Policy.Binding ?? "当前没有可授权的学校绑定。";
        ExamPlanPolicyMessage.Text = state?.PlanPolicy?.Message ?? "后台尚未提供考试方案通道。";
        RemoteExamPolicyMessage.Text = state?.Policy.Message ?? "后台未连接，无法读取本机许可。";
        RemoteExamRuntimeMessage.Text = RemoteExamPresentation.Runtime(state);
        RemoteExamRuntimeDetails.Text = RemoteExamPresentation.RuntimeDetails(state);
        RemoteExamRuntimeDetailsPanel.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        RemoteExamHistory.ShowHistory(state?.History);
        RemoteExamCheckButton.Content = state?.AutomaticPaused == true ? "核实当前考试状态" : "检查考试环境";
        UpdateRemoteExamControls();
    }

    private void ShowRemoteExamFeedback(RemoteExamFeedback feedback)
    {
        RemoteExamCheckMessage.Text = string.Join("\n", new[] { feedback.Title, feedback.Message, feedback.NextAction }
            .Where(text => text.Length > 0));
        RemoteExamCheckDetails.Text = feedback.Details;
        RemoteExamCheckDetailsPanel.IsExpanded = false;
        RemoteExamCheckDetailsPanel.Visibility = feedback.Details.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateRemoteExamControls()
    {
        RemoteExamCheckButton.IsEnabled = !_remoteExamBusy;
        RemoteExamEndButton.IsEnabled = !_remoteExamBusy && _inspectedPause is not null &&
            _inspectedPause == PauseIdentity(_remoteExamState);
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
                "请先在「课堂模式」返回日常。若切换未完成，请先恢复切换前设置并处理现场软件。原计划仍启用且条件满足时，当前课时可能立即开始录制。",
                "确认解除暂停"),
            Current, () => ShowRemoteExamFeedback(new("暂停状态已变化", "未提交操作，请重新核实。", "", "")),
            () => SendRemoteExamAsync(new("end-local", pause.Revision, OperationId: pause.Operation)));
    }

    private async Task SendRemoteExamAsync(RemoteExamCommand command)
    {
        _remoteExamUiGeneration++;
        _remoteExamBusy = true;
        _inspectedPause = null;
        UpdateRemoteExamControls();
        ShowRemoteExamFeedback(new("正在请求解除本次自动录课暂停…", "请等待后台确认。", "", ""));
        try
        {
            var reply = await ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "remoteexam.command", RemoteExam: command));
            ApplyRemoteExam(reply.RemoteExam);
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(reply, RemoteExamLocalAction.EndPause));
        }
        catch (Exception e) when (IsManagementError(e))
        {
            ApplyRemoteExam(null);
            ShowRemoteExamFeedback(new("操作结果待核实", "未收到后台确认，不能认定暂停已解除。",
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
            if (inspecting && response.Outcome == "Succeeded")
                _inspectedPause = PauseIdentity(response.RemoteExam);
            ApplyRemoteExam(response.RemoteExam);
            ShowRemoteExamFeedback(RemoteExamPresentation.Feedback(response,
                inspecting ? RemoteExamLocalAction.InspectCurrent : RemoteExamLocalAction.CheckEnvironment));
        }
        catch (Exception error) when (IsManagementError(error))
        {
            ApplyRemoteExam(null);
            ShowRemoteExamFeedback(new("检查结果未读取", "未能读取检查结果，不能认定检查通过。",
                "核对后台连接后重新检查；没有请求执行软件切换。", ""));
        }
        finally { _remoteExamBusy = false; UpdateRemoteExamControls(); }
    }
}
