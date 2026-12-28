using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private Guid? _guardGeneration;
    private bool _guardStartupFailed, _guardRequestFailed, _hostStartupFailed;
    private Action? _guardReturn;

    private void GuardNavClicked(object sender, RoutedEventArgs e) => OpenGuard(null, null);

    private void GuardLinkClicked(object sender, RoutedEventArgs e)
    {
        if (sender == HomeGuardAlert)
        {
            double position = HomePage.VerticalOffset;
            OpenGuard("返回主页", () =>
            {
                SelectPage(false);
                HomePage.ScrollToVerticalOffset(position);
                if (HomeGuardAlert.IsVisible) HomeGuardAlert.Focus();
                else HomeNav.Focus();
            }, _homeWebsiteAlert ? GuardWebsiteTab : GuardRuntimeTab);
        }
        else
        {
            double position = SettingsScroll.VerticalOffset;
            OpenGuard("返回常规", () =>
            {
                ShowSettingsCategory("General");
                LoginGuardLink.Focus();
                SettingsScroll.ScrollToVerticalOffset(position);
            });
        }
    }

    private void ShowGuardFromStudy()
    {
        if (_noiseWindow is not { } manual) return;
        double position = manual.ManualPageScroll.VerticalOffset;
        OpenGuard("返回手动自习", () =>
        {
            ShowStudyWorkspace("Manual");
            manual.ManualGuardLink.Focus();
            manual.ManualPageScroll.ScrollToVerticalOffset(position);
        });
    }

    private void OpenGuard(string? label, Action? back, Button? section = null)
    {
        _guardReturn = back;
        GuardBack.Content = label;
        GuardBack.Visibility = back == null ? Visibility.Collapsed : Visibility.Visible;
        ShowGuardSection(section ?? GuardRuntimeTab);
        ShowSettingsCategory("Guard");
    }

    private void GuardSectionClicked(object sender, RoutedEventArgs e) => ShowGuardSection((Button)sender);

    private void ShowGuardSection(Button section)
    {
        void Select(Button tab, FrameworkElement panel)
        {
            tab.Tag = section == tab ? "active" : null;
            panel.Visibility = section == tab ? Visibility.Visible : Visibility.Collapsed;
        }
        Select(GuardRuntimeTab, GuardRuntimeCard);
        Select(GuardWebsiteTab, GuardWebsitePanel);
        Select(GuardPermissionTab, GuardPermissionPanel);
        Select(GuardMaintenanceTab, GuardMaintenancePanel);
        GuardDiagnostics.IsExpanded = false;
        GuardCopyResult.Text = "";
        SettingsScroll.ScrollToTop();
        if (section == GuardWebsiteTab) RenderWebsiteGuard();
        if (section == GuardMaintenanceTab) RefreshClassroomGuard();
    }

    private void ResetGuardContext()
    {
        _websiteLastCheck = null;
        _websiteUnsupported = false;
        ClearGuardReadings();
    }

    private void ClearGuardReadings()
    {
        ++_guardContext;
        _permissionQuery = 0;
        _lastUpdateRecord = null;
        GuardCopyResult.Text = "";
        GuardUpdateRecord.Text = UpdateRecord;
        ClearWebsiteGuard();
        ClearGuardPermissions();
    }

    private void GuardBackClicked(object sender, RoutedEventArgs e) => _guardReturn?.Invoke();

    private void GuardSurfaceVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) RefreshClassroomGuard();
    }

    private void UpdateGuardConnection()
    {
        if (_model.HostConnected == true) _hostStartupFailed = false;
        GuardMaintenance.Text = MaintenanceMessage;
        GuardConnection.Text = _model.HostConnected switch
        {
            true => "已连接本机后台。",
            _ when _hostStartupFailed => "后台启动失败，请联系维护人员检查安装和启动任务。",
            false when _lifetime.IsCancellationRequested => "后台连接已结束。",
            false => "后台未连接，正在重试。",
            _ => "正在连接本机后台。"
        };
    }

    private ClassroomGuardPresentation RefreshClassroomGuard()
    {
        bool managed = _managedStartupReachable == true && _managedStartup is { Managed: true };
        var task = managed ? _managedLoginTask : null;
        GuardLogin.Text = managed ? "由学校管理。" : LoginStartupMessage.Text;
        var state = ClassroomGuardPresentation.Read(GuardFiles.ForPipe(_pipe), _guardGeneration, DateTimeOffset.UtcNow,
            task?.Maintenance == true || File.Exists(Path.Combine(AppContext.BaseDirectory, "guard-maintenance.json")),
            _guardStartupFailed, _guardRequestFailed);
        GuardRecovery.Text = state.Recovery;
        GuardWake.Text = state.Wake;
        GuardReport.Text = state.Diagnostics;
        _guardInMaintenance = state.InMaintenance;
        UpdateGuardConnection();
        GuardUpdateRecord.Text = UpdateRecord;

        _runtimeAlert = state.Paused ? null : state.Alert ?? (task?.Registration switch
        {
            LoginTaskRegistration.Missing or LoginTaskRegistration.Disabled or LoginTaskRegistration.Conflicting =>
                "请检查登录与恢复任务",
            _ when _hostStartupFailed => "本机后台启动失败",
            _ => null
        });
        UpdateGuardAlert();
        return state;
    }

    private string? _runtimeAlert;
    private bool _homeWebsiteAlert;

    private void UpdateGuardAlert()
    {
        _homeWebsiteAlert = _runtimeAlert == null && _websiteView.Alert != null;
        string? alert = _guardInMaintenance ? null : _runtimeAlert ?? _websiteView.Alert;
        HomeGuardMessage.Text = alert == null ? "" : $"课堂守护 · {alert}　查看详情 ›";
        HomeGuardAlert.Visibility = alert == null ? Visibility.Collapsed : Visibility.Visible;
    }
}
