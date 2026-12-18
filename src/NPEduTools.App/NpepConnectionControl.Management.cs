using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class NpepConnectionControl
{
    private sealed record Verification(string Pipe, HostRequest Target, NoiseProtectionState State,
        TaskCompletionSource<Guid?> Result);
    private Verification? _verification;
    private int _managementVisit;
    private Guid? _providerRelease;

    private async void PauseClicked(object sender, RoutedEventArgs e)
    {
        if (_session is not { CanPause: true } session) return;
        ManagementFeedback.Text = "";
        await session.PauseOrResumeAsync();
    }

    private void UnpairClicked(object sender, RoutedEventArgs e) => ReviewRemoval((Button)sender, false);
    private void ChangeProviderClicked(object sender, RoutedEventArgs e) => ReviewRemoval((Button)sender, true);

    private void ReviewRemoval(Button source, bool changeProvider)
    {
        if (_session is not { CanUnpair: true, Removal: { } target } session) return;
        ManagementFeedback.Text = "";
        bool pending = target.State is "PENDING" or "APPROVED" or "CREATING";
        string action = session.UnpairLabel;
        string effect = session.CancellingReplacement
            ? "将取消这台新机的换机申请，并清除本机保存的候选凭据。若学校仍显示待审，请联系管理员核对。"
            : pending
                ? "将清除本机的配对申请和凭据。若学校服务无法连接，请联系管理员核对申请状态。"
                : "解绑后将停止学校通知、远程操作和状态上报，并删除本机配对凭据。若学校服务无法连接，可能还需要管理员撤销登记。";
        if (changeProvider) effect += "\n完成后需填写新地址并重新配对。";
        RemovalReview.CancelButton.Content = pending ? "保留申请" : "保留绑定";
        string label = target.Label.Length > 0 ? target.Label : session.Stage;
        string detail = target.Origin.Length > 0 ? $"当前服务　{target.Origin}" : "当前服务地址未记录";
        if (!string.IsNullOrWhiteSpace(target.Device)) detail += $"\n申请设备　{target.Device}";
        RemovalReview.Open(source, ConnectionOverview,
            new(changeProvider ? "更换服务提供商" : action, label, detail, effect, action),
            () => ReferenceEquals(_session, session) && session.Removal == target,
            () => ManagementFeedback.Text = "学校连接或申请已变化，本次操作未提交，请重新核对。",
            async () =>
            {
                int visit = _managementVisit;
                if (!await session.UnpairAsync(target.Revision) || visit != _managementVisit) return;
                ClearComparison();
                if (!changeProvider) return;
                _providerRelease = session.OperationId;
                FollowProviderChange(session);
            });
    }

    private void FollowProviderChange(NpepConnectionSession session)
    {
        if (_providerRelease is not { } id || session.IsWorking) return;
        _providerRelease = null;
        if (!IsVisible || !session.ShowCreate || id != session.OperationId) return;
        int visit = _managementVisit;
        Dispatcher.InvokeAsync(() =>
        {
            if (_managementVisit != visit || !OriginInput.IsVisible || !session.CanEdit || id != session.OperationId) return;
            OriginInput.Focus();
            OriginInput.SelectAll();
            OriginInput.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    internal Task<HostRequest?> AuthorizeActionAsync(string pipe, HostRequest target, CancellationToken lifetime)
    {
        int visit = _managementVisit;
        bool Current() => IsVisible && visit == _managementVisit && !lifetime.IsCancellationRequested;
        return NoiseManagementDialog.AuthorizeAsync(Window.GetWindow(this), pipe, target,
            stillCurrent: Current, reportBlocked: message =>
            {
                if (!Current()) return;
                ManagementFeedback.Text = message;
                ManagementFeedback.BringIntoView();
            },
            verifySchoolAction: state => VerifyActionAsync(pipe, target, state));
    }

    private async Task<Guid?> VerifyActionAsync(string pipe, HostRequest target, NoiseProtectionState state)
    {
        if (_verification is not null || _session is not { } session || !IsVisible) return null;
        var verification = new Verification(pipe, target, state, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _verification = verification;
        string action = target.Npep?.Action == "pause" ? "暂停互联" : session.UnpairLabel;
        ManagementHeading.Text = action + " · 管理验证";
        ManagementTarget.Text = session.RemovalLabel.Length > 0 ? session.RemovalLabel : session.BoundOrigin;
        ManagementLabel.Text = CalibrationAccess.Label(state);
        ManagementError.Text = "";
        ManagementPassword.Clear();
        SubmitManagement.IsEnabled = ManagementPassword.IsEnabled = true;
        ConnectionOverview.Visibility = Visibility.Collapsed;
        ManagementPanel.Visibility = Visibility.Visible;
        ManagementPassword.Focus();
        ManagementPanel.BringIntoView();
        try { return await verification.Result.Task; }
        finally
        {
            _verification = null;
            ManagementPassword.Clear();
            ManagementPanel.Visibility = Visibility.Collapsed;
            ConnectionOverview.Visibility = Visibility.Visible;
        }
    }

    private void LeaveManagement()
    {
        _managementVisit++;
        _providerRelease = null;
        ManagementPassword.Clear();
        _verification?.Result.TrySetResult(null);
        ManagementFeedback.Text = "";
    }

    private void ManagementKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CancelManagementClicked(sender, e);
    }

    private void CancelManagementClicked(object sender, RoutedEventArgs e)
    {
        ManagementPassword.Clear();
        _verification?.Result.TrySetResult(null);
    }

    private async void SubmitManagementClicked(object sender, RoutedEventArgs e)
    {
        if (_verification is not { } verification || !SubmitManagement.IsEnabled || !ManagementPanel.IsVisible) return;
        bool Current() => ReferenceEquals(_verification, verification) && !verification.Result.Task.IsCompleted;
        if (!Current()) return;
        var command = ClassroomActionAccess.AuthorizeCommand(verification.State, verification.Target,
            "default", ManagementPassword.Password);
        ManagementPassword.Clear();
        if (!NoiseManagementContract.Valid(command))
        {
            ManagementError.Text = "请输入 8 至 128 位管理口令，不含控制字符。";
            ManagementPassword.Focus();
            return;
        }
        SubmitManagement.IsEnabled = ManagementPassword.IsEnabled = false;
        ManagementError.Text = "正在验证…";
        try
        {
            var reply = await NoiseManagementDialog.Request(verification.Pipe,
                new(Protocol.Version, Guid.NewGuid(), "noise.management.command", NoiseManagement: command));
            if (!Current()) return;
            if (ClassroomActionAccess.Ticket(reply, verification.State) is { } ticket)
                verification.Result.TrySetResult(ticket);
            else ManagementError.Text = reply.Outcome == "Succeeded" ? "验证结果与原会话不符，请取消后重新核对。" :
                CalibrationAccess.Message(reply.ErrorCode, reply.Message, verification.State);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (Current()) ManagementError.Text = "未收到验证结果，未继续操作。请检查后台连接。";
        }
        finally
        {
            if (Current())
            {
                SubmitManagement.IsEnabled = ManagementPassword.IsEnabled = true;
                ManagementPassword.Focus();
            }
        }
    }
}
