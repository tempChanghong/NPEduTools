using System.Windows;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private bool PassiveNotificationPreview(Window window) =>
        window == _notificationPreview && window is SchoolNotificationWindow
            { RequiresResponse: false, IsActive: false, BeforeDismissAsync: null, Notification.IsPreview: true };

    private string? DesktopMaintenanceBlock(bool local)
    {
        if (_exiting || _adminBusy || _actionInProgress || _touchBusy || !IsEnabled) return "ACTIVITY";
        if (_configurationLoaded && HasClassIslandPathDraft) return "DRAFT";
        if (_quick?.IsKeyboardFocusWithin == true) return "WINDOW";
        foreach (Window window in Application.Current.Windows)
        {
            if (window == this || window == _quick || !window.IsVisible) continue;
            // Only a passive sample is disposable. Real notices own delivery/receipt state.
            if (local && PassiveNotificationPreview(window)) continue;
            return "WINDOW";
        }
        return null;
    }

    private bool DesktopIdleForMaintenance() => !IsVisible && !_exitBusy && DesktopMaintenanceBlock(false) is null;

    private bool LocalDesktopReady(LocalUpgradeRequest request)
    {
        var reason = _recording.State.Active ? "RECORDING" : DesktopMaintenanceBlock(true);
        if (reason is null) return true;
        request.PublishState("BUSY", reason);
        return false;
    }

    private async Task WatchSchoolMaintenanceAsync()
    {
        var token = _lifetime.Token;
        Guid localAttempt = Guid.Empty;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, token);
                if (_pipe == PipeEndpoint.DefaultName && LocalUpgradeRequest.Read(AppContext.BaseDirectory) is { } pending)
                {
                    if (pending.Id != localAttempt)
                    {
                        localAttempt = pending.Id;
                        await RespondToLocalUpgradeAsync(pending, token);
                    }
                    continue;
                }
                if (!DesktopIdleForMaintenance()) continue;
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(token);
                poll.CancelAfter(TimeSpan.FromSeconds(2));
                long context = _guardContext;
                var status = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), "software.update.status"),
                    poll.Token, StartupElevation.VerifyMaintenanceHost);
                if (context == _guardContext && _model.HostConnected == true &&
                    status is { Outcome: "Succeeded", SoftwareUpdate: { } update })
                    RememberUpdateCheck(update);
                if (status.SoftwareUpdate?.State != "WAITING_DESKTOP" || !DesktopIdleForMaintenance()) continue;
                _exitBusy = true;
                IsEnabled = false;
                if (_quick is not null) _quick.IsEnabled = false;
                try
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                    wait.CancelAfter(TimeSpan.FromSeconds(15));
                    var reply = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(),
                        "software.update.desktop-ready", TimeoutMs: 15000), wait.Token, StartupElevation.VerifyMaintenanceHost);
                    if (reply is { Outcome: "Succeeded", Message: "CLOSE" })
                    {
                        _exiting = true;
                        Close();
                        return;
                    }
                }
                finally
                {
                    if (!_exiting)
                    {
                        IsEnabled = true;
                        if (_quick is not null) _quick.IsEnabled = true;
                        _exitBusy = false;
                    }
                }
            }
            catch (Exception e) when (IsManagementError(e) || e is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException) { }
        }
    }

    private async Task RespondToLocalUpgradeAsync(LocalUpgradeRequest pending, CancellationToken token)
    {
        if (_exitBusy) { pending.PublishState("BUSY", "ACTIVITY"); return; }
        if (!LocalDesktopReady(pending)) return;

        _exitBusy = true;
        try
        {
            using var statusDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            statusDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            var status = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), ClassroomActionAccess.StatusCapability),
                statusDeadline.Token, StartupElevation.VerifyMaintenanceHost);
            if (status is not { Outcome: "Succeeded", NoiseProtection: { } access })
            { pending.PublishState("UNAVAILABLE"); return; }
            var mode = ClassroomActionAccess.Mode(access, "maintenance");
            if (access.Protected) { pending.PublishState("BUSY", "STUDY"); return; }
            if (access.ManagedBackgroundPolicyPending || access.ManagedBackground && mode == "default" ||
                ClassroomActionAccess.Blocked(access, mode) is not null)
            { pending.PublishState("POLICY"); return; }

            var stopRequest = new HostRequest(1, pending.Id, "host.stop", TimeoutMs: 15000);
            var authorized = mode == "default" ? stopRequest : await NoiseManagementDialog.AuthorizeAsync(this, _pipe, stopRequest,
                expectedAccess: access, reportBlocked: message => HomeMessage.Text = message, stillCurrent: pending.IsCurrent,
                forLocalUpgrade: true);
            if (authorized is null) { pending.PublishState("POLICY"); return; }
            if (!pending.IsCurrent()) return;
            if (!LocalDesktopReady(pending)) return;
            token.ThrowIfCancellationRequested();
            // Closing the sample releases its runtime reservation before the Host reserves the upgrade.
            if (_notificationPreview is { } preview && PassiveNotificationPreview(preview))
            {
                preview.Shutdown();
                if (!pending.IsCurrent() || !LocalDesktopReady(pending)) return;
            }
            IsEnabled = false;
            if (_quick is not null) _quick.IsEnabled = false;
            // The Host also closes its watch subscription during an accepted stop.
            // That cancellation must not discard the separate handoff reply.
            using var handoffDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var reply = await HostClient.RequestAsync(_pipe, authorized with { Capability = LocalUpgradeRequest.Capability },
                handoffDeadline.Token, StartupElevation.VerifyMaintenanceHost);
            if (reply is { Outcome: "Succeeded", Message: "CLOSE" })
            {
                _exiting = true;
                Close();
            }
            else pending.ReportMissingReply();
        }
        catch (Exception e) when (IsManagementError(e) || e is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        { pending.ReportMissingReply(); }
        finally
        {
            if (!_exiting)
            {
                IsEnabled = true;
                if (_quick is not null) _quick.IsEnabled = true;
                _exitBusy = false;
            }
        }
    }
}
