using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace NPEduTools.App;

public partial class MainWindow
{
    private bool _canRestoreWithLaunch;
    private string? _quickAvoidanceReason;
    private bool _openQuickFeedbackTracksAvoidance;
    private Forms.ToolStripMenuItem? _trayShowSidebar;
    private bool CanRestoreMainWindow => _canRestoreWithLaunch || _tray is { Visible: true };

    private void SetOpenQuickFeedback(string? message, bool tracksAvoidance = false)
    {
        _openQuickFeedbackTracksAvoidance = tracksAvoidance;
        OpenQuickFeedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        OpenQuickFeedbackText.Text = message ?? "";
        if (message is not null && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (OpenQuickFeedbackText.IsVisible && OpenQuickFeedbackText.Text == message)
                    UIElementAutomationPeer.CreatePeerForElement(OpenQuickFeedbackText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }));
    }

    private void RefreshSidebarVisibility()
    {
        bool hidden = _quick?.ManuallyHidden == true;
        bool edge = _quick?.CanShowEntry == true;
        bool tray = _tray is { Visible: true };
        CollapseToEdgeLabel.Text = edge ? "收起到屏边" : tray ? "收起到托盘" : "收起主窗";
        CollapseToEdgeButton.ToolTip = edge ? "后台继续运行，可从屏边入口打开主窗。" :
            tray ? "后台继续运行，可从系统托盘打开主窗。" :
            CanRestoreMainWindow ? "后台继续运行，重新打开 NPEduTools 可返回主窗。" : "暂时没有可用的入口，主窗将保持打开。";
        SidebarVisibilityButton.Content = hidden ? "显示屏边入口" : "隐藏屏边入口";
        SidebarVisibilityButton.IsEnabled = _quick?.CanHideManually == true;
        SidebarVisibilityHint.Text = _quick?.CanHideManually != true
            ? "暂时没有可用的找回入口，将保留屏边快捷入口。"
            : hidden
                ? "屏边入口已隐藏，后台继续运行。"
                : _quick.IsAutoHidden
                    ? "屏边入口暂时避让，结束后会显示。"
                    : _tray is { Visible: true }
                        ? "隐藏后可从这里或系统托盘恢复。"
                        : "隐藏后可重新打开 NPEduTools，在这里恢复。";
        if (_trayShowSidebar is not null) _trayShowSidebar.Available = hidden;
    }

    private bool SetSidebarHidden(bool hidden)
    {
        if (_quick?.SetManuallyHidden(hidden) == true)
        {
            if (!_openQuickFeedbackTracksAvoidance && OpenQuickFeedback.Visibility == Visibility.Visible) SetOpenQuickFeedback(null);
            return true;
        }
        SidebarVisibilityHint.Text = "未能保存屏边入口的显示设置，请重试。";
        return false;
    }

    private void SidebarVisibilityClicked(object sender, RoutedEventArgs e)
    {
        if (_quick is { } sidebar) SetSidebarHidden(!sidebar.ManuallyHidden);
    }

    private void ShowSidebarFromTray()
    {
        if (!SetSidebarHidden(false))
        {
            SelectSettingsCategory("General");
            ShowSettings();
            return;
        }
        if (_quick?.IsAutoHidden == true)
            _tray?.ShowBalloonTip(3000, "屏边入口", "当前正在避让，结束后会显示。", Forms.ToolTipIcon.Info);
    }
}
