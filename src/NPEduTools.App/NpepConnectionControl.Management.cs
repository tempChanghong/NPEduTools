using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class NpepConnectionControl
{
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
        if (changeProvider) effect += "\n完成后请填写并核对新地址，再重新配对。";
        RemovalReview.CancelButton.Content = pending ? "保留申请" : "保留绑定";
        string label = target.Label.Length > 0 ? target.Label : session.Stage;
        string detail = target.Origin.Length > 0 ? $"当前服务　{target.Origin}" : "当前服务地址未记录";
        if (!string.IsNullOrWhiteSpace(target.Device)) detail += $"\n申请设备　{target.Device}";
        RemovalReview.Open(source, ConnectionOverview,
            new(changeProvider ? "更换学校服务" : action, label, detail, effect, action, Destructive: true),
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
            verifyInWorkspace: (prepared, state, mode) =>
            {
                if (_session is not { } session || !Current()) return Task.FromResult<Guid?>(null);
                string action = target.Npep?.Action == "pause" ? "暂停互联" : session.UnpairLabel;
                string label = session.RemovalLabel.Length > 0 ? session.RemovalLabel : session.BoundOrigin;
                return ManagementPanel.VerifyAsync(ConnectionOverview, pipe, prepared, state, mode, action, label);
            });
    }

    private void LeaveManagement()
    {
        _managementVisit++;
        _providerRelease = null;
        ManagementPanel.Cancel();
        ManagementFeedback.Text = "";
    }
}
