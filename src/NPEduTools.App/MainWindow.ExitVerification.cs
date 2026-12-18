using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private bool _timedExitActive;
    private long _exitPageVersion;

    private bool IsExitPageCurrent(long visit) => visit == _exitPageVersion && IsVisible &&
        WindowState != WindowState.Minimized && !_lifetime.IsCancellationRequested;

    private void InitializeExitVerification()
    {
        StateChanged += (_, _) =>
        {
            if (_timedExitActive && WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        };
        Closed += (_, _) => ExitVerification.Cancel();
    }

    private async Task<Guid?> VerifyWorkspaceExitAsync(HostRequest target, NoiseProtectionState state, string mode,
        StudyExitState? attempt, long started, Action<string> report)
    {
        if (_lifetime.IsCancellationRequested) return null;
        if (attempt is not null && (!IsVisible || WindowState == WindowState.Minimized)) RestoreWindow();
        if (!IsVisible || WindowState == WindowState.Minimized) return null;

        _timedExitActive = attempt is not null;
        CloseOverflow(false);
        CloseDecision(false);
        ExitFeedback.Visibility = Visibility.Collapsed;
        WorkspaceSidebarSurface.IsEnabled = WorkspaceContentSurface.IsEnabled = false;
        ExitCountdown.Visibility = attempt is null ? Visibility.Collapsed : Visibility.Visible;
        ExitVerificationLayer.Visibility = Visibility.Visible;
        try
        {
            string label = state.Protected ? "退出后台并停止本场定时监测" : "退出本机后台";
            string detail = attempt is null ? "验证仅用于本次退出。取消后后台继续运行。" :
                mode == "usb" || mode == "either" && !state.Configured
                    ? "倒计时已开始，无法取消。超时将结束本次验证并在大屏上显示提醒。"
                    : "倒计时已开始，无法取消。口令输错一次或超时，将结束本次验证并在大屏上显示提醒。";
            var verification = ExitVerification.VerifyAsync(null, _pipe, target, state, mode, "退出后台", label, detail, _timedExitActive);
            if (attempt is not null)
                await ObserveExitAttemptAsync(attempt, started, verification, report);
            return await verification;
        }
        finally
        {
            ExitVerification.Cancel();
            ExitVerification.IsEnabled = true;
            _timedExitActive = false;
            ExitVerificationLayer.Visibility = Visibility.Collapsed;
            WorkspaceSidebarSurface.IsEnabled = WorkspaceContentSurface.IsEnabled = true;
        }
    }

    private async Task ObserveExitAttemptAsync(StudyExitState attempt, long started, Task<Guid?> verification, Action<string> report)
    {
        double deadline = attempt.VerificationRemainingSeconds;
        bool announced = false;
        ExitTimeBar.Maximum = Math.Max(1, deadline);
        double Elapsed() => Stopwatch.GetElapsedTime(started).TotalSeconds;
        void RenderTime()
        {
            double remaining = Math.Max(0, deadline - Elapsed());
            ExitRemaining.Text = $"验证剩余 {Math.Ceiling(remaining):0} 秒";
            ExitRemaining.SetResourceReference(TextBlock.ForegroundProperty, remaining <= 10 ? "TeacherWarningBrush" : "TeacherAccentBrush");
            ExitTimeBar.Value = remaining;
            if (!announced && remaining is > 0 and <= 10)
            {
                announced = true;
                if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                    UIElementAutomationPeer.CreatePeerForElement(ExitRemaining)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }

        RenderTime();
        while (!verification.IsCompleted && !_lifetime.IsCancellationRequested)
        {
            var read = ReadStudyExitAsync();
            while (!read.IsCompleted && !verification.IsCompleted && Elapsed() < deadline)
            {
                await Task.WhenAny(verification, read, Task.Delay(200));
                RenderTime();
            }
            if (verification.IsCompleted) return;
            if (!read.IsCompleted) ExitVerification.IsEnabled = false;
            var current = await read;
            if (verification.IsCompleted) return;
            if (current is not null)
            {
                if (current.AttemptId != attempt.AttemptId)
                {
                    report("退出验证已变更，本次未继续。请重新核对。");
                    break;
                }
                // A status poll can observe acceptance before the scoped ticket arrives.
                if (current.State == "Succeeded" && ExitVerification.Submitting)
                {
                    ExitRemaining.Text = "正在确认验证结果…";
                    ExitVerification.IsEnabled = false;
                    while (!verification.IsCompleted && ExitVerification.Submitting)
                        await Task.WhenAny(verification, Task.Delay(100));
                    if (verification.IsCompleted) return;
                    report("未收到本次退出的有效授权，未继续退出。");
                    break;
                }
                if (current.State != "Waiting")
                {
                    if (current.State == "Failed")
                    {
                        report("退出验证未通过，后台继续运行。");
                        ShowStudyExitWarning(current);
                    }
                    else report("本次退出验证已结束，未继续退出。");
                    break;
                }
                deadline = Math.Min(deadline, Elapsed() + current.VerificationRemainingSeconds);
            }
            RenderTime();
            if (Elapsed() >= deadline)
            {
                report("验证时间已到，未继续退出。请核对后台状态。");
                break;
            }
            await Task.WhenAny(verification, Task.Delay(TimeSpan.FromSeconds(Math.Clamp(deadline - Elapsed(), 0, 0.25))));
        }
        ExitVerification.Cancel();
    }
}
