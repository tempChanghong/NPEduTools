using System.Windows;
using System.Windows.Input;
using System.Windows.Automation.Peers;

namespace NPEduTools.App;

public partial class MainWindow
{
    private sealed record Decision(FrameworkElement Source, Action Continue, Func<bool>? IsCurrent);
    private Decision? _decision;

    private void DismissWorkspaceActions()
    {
        _exitPageVersion++;
        if (!_timedExitActive && ExitVerificationLayer.IsVisible) ExitVerification.Cancel();
        CloseOverflow(false);
        CloseDecision(false);
    }

    private void OpenDecision(Decision decision, string heading, string topic, string detail,
        string notice, string stay, string proceed, bool destructive = false)
    {
        DismissWorkspaceActions();
        _decision = decision;
        DecisionHeading.Text = heading;
        DecisionTopic.Text = topic;
        DecisionDetail.Text = detail;
        DecisionNotice.Text = notice;
        DecisionStay.Content = stay;
        DecisionContinue.Content = proceed;
        DecisionContinue.Visibility = Visibility.Visible;
        DecisionContinue.SetResourceReference(StyleProperty, destructive ? "TeacherButton" : "TeacherPrimary");
        if (destructive) DecisionContinue.SetResourceReference(ForegroundProperty, "TeacherErrorBrush");
        else DecisionContinue.ClearValue(ForegroundProperty);
        WorkspaceDecision.Visibility = Visibility.Visible;
        WorkspaceDecision.ScrollToTop();
        WorkspaceDecision.UpdateLayout();
        // The edge panel may still own keyboard focus while the main window is reactivating.
        if (!DecisionStay.Focus())
        {
            FocusManager.SetFocusedElement(this, DecisionStay);
            Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_decision, decision) && IsActive && !WorkspaceDecision.IsKeyboardFocusWithin)
                    DecisionStay.Focus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void CloseDecision(bool restoreFocus)
    {
        if (_decision is not { } decision) return;
        _decision = null;
        WorkspaceDecision.Visibility = Visibility.Collapsed;
        if (!restoreFocus) return;
        var target = decision.Source;
        if (!target.IsVisible || !target.IsEnabled)
            target = _workspaceOverflowCandidates.Contains(target) && WorkspaceNavigationMore.IsVisible
                ? WorkspaceNavigationMore : WorkspaceUsbBack;
        if (!target.IsVisible || !target.IsEnabled) target = WorkspaceFoldNavigation;
        target.BringIntoView();
        target.Focus();
    }

    private void DecisionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseDecision(true);
    }

    private void DecisionStayClicked(object sender, RoutedEventArgs e) => CloseDecision(true);
    private void DecisionContinueClicked(object sender, RoutedEventArgs e)
    {
        RevalidateCalibrationDecision();
        if (_decision is not { } decision || !DecisionContinue.IsVisible || WindowState == WindowState.Minimized) return;
        CloseDecision(false);
        decision.Continue();
    }

    private void RevalidateCalibrationDecision()
    {
        if (_decision?.IsCurrent is not { } valid) return;
        if (DecisionContinue.Visibility != Visibility.Visible)
        {
            DecisionDetail.Text = WorkspaceUsbContext.Text;
            return;
        }
        if (valid()) return;
        DecisionHeading.Text = "校准状态已变化";
        DecisionTopic.Text = "本次没有切换页面";
        DecisionDetail.Text = WorkspaceUsbContext.Text;
        DecisionNotice.Text = "请先查看当前采样和仪表状态，再决定是否切换。";
        DecisionStay.Content = "返回校准";
        DecisionContinue.Visibility = Visibility.Collapsed;
        DecisionStay.Focus();
    }

    private void NavigateFromCalibration(string destination, FrameworkElement? anchor, Action navigate)
    {
        if (_lifetime.IsCancellationRequested) return;
        if (WorkspaceCalibration.Visibility != Visibility.Visible ||
            _workspaceCalibrationController is not NoiseReferenceWindow { HasActiveSample: true } reference)
        {
            navigate();
            return;
        }
        RestoreWindow();
        var visit = reference.UsbSamplingIdentity;
        var source = anchor ?? Keyboard.FocusedElement as FrameworkElement ?? WorkspaceUsbBack;
        bool Current() => !_lifetime.IsCancellationRequested && WorkspaceCalibration.IsVisible &&
            _workspaceCalibrationController == reference && reference.HasActiveSample && reference.UsbSamplingIdentity == visit;
        OpenDecision(new(source, navigate, Current), $"切换到{destination}？", "USB 声级计校准 (Beta) · " + reference.UsbReturnStatus,
            reference.UsbWorkspaceContext, "切换后仍可从顶栏返回本次校准。自动续采可能暂停，请返回后核对采样进度。",
            "留在校准页", "切换到" + destination);
    }

    private void UpdateCalibrationReturn()
    {
        if (WorkspaceCalibration.Visibility == Visibility.Visible || _workspaceCalibrationController is null)
        {
            ResumeCalibration.Visibility = Visibility.Collapsed;
            return;
        }
        string status = _workspaceCalibrationController is NoiseReferenceWindow reference ? reference.UsbReturnStatus : "连接仪表";
        ResumeCalibration.ToolTip = WorkspaceUsbContext.Text;
        string label = "← 返回校准 · " + status;
        if (!Equals(ResumeCalibration.Content, label)) ResumeCalibration.Content = label;
        ResumeCalibration.Visibility = Visibility.Visible;
    }

    private void ResumeCalibrationClicked(object sender, RoutedEventArgs e)
    {
        if (!ResumeCalibration.IsVisible || _workspaceCalibrationController is null) return;
        RestoreWorkspaceCalibration();
        WorkspaceUsbBack.Focus();
    }

    private void DismissExitFeedbackClicked(object sender, RoutedEventArgs e)
    {
        ExitFeedback.Visibility = Visibility.Collapsed;
        if (!ExitButton.Focus()) WorkspaceFoldNavigation.Focus();
    }

    private void ShowExitFeedback(string message)
    {
        ExitFeedbackText.Text = message;
        ExitFeedback.Visibility = Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(ExitFeedbackText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ReviewBackgroundExit()
    {
        ExitFeedback.Visibility = Visibility.Collapsed;
        OpenDecision(new(ExitButton, () => _ = StopHostAsync(reviewed: true), null), "退出后台？",
            "本场自习监测将停止，后续排程保留",
            _quick?.CanShowEntry == true || CanRestoreMainWindow
                ? $"自动录课会关闭，当前录制将尝试保存。要保留后台任务，请取消后选择「{CollapseToEdgeLabel.Text}」。"
                : "自动录课会关闭，当前录制将尝试保存。要保留后台任务，请取消退出。",
            "下一步核对退出权限，学校可能按设置拍照。限时验证开始后无法取消。", "取消", "继续退出", destructive: true);
    }
}
