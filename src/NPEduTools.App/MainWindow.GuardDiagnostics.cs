using System.Runtime.InteropServices;
using System.Windows;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private bool _guardInMaintenance;
    private long _guardContext;
    private string? _lastUpdateRecord;
    private string UpdateRecord => _lastUpdateRecord ?? "本次连接暂无学校更新记录。";
    private string MaintenanceMessage => _guardInMaintenance
        ? "正在维护，自动恢复已暂停。请等维护结束后再检查。"
        : _model.HostConnected == true ? "当前未检测到本机维护任务。" : "后台未连接，维护状态待核实。";

    // Observe only the idle desktop's existing check. A separate status query can reconcile
    // school enrollment. Opening diagnostics must never initiate that work or signal readiness.
    internal void RememberUpdateCheck(SoftwareUpdateStatus update)
    {
        string result = update switch
        {
            { Reason: "STATE_UNKNOWN" or "SOFTWARE_UPDATE_UNSUPPORTED" } => "状态待核实",
            { Enrollment: "INVITED" } => "请在软件中心核对学校邀请",
            { Enrollment: "MANAGED", LocalConsent: true } => update.State switch
            {
                "WAITING_DESKTOP" => "等待本机空闲",
                "APPROVED" => "等待安装",
                "DEFERRED" => "已推迟",
                "INSTALLING" => "正在安装",
                "AWAITING_RESTART" => "等待重启",
                "SUCCEEDED" => "更新成功",
                "FAILED" => "更新未完成，请在软件中心查看详情",
                null => "暂无更新安排",
                _ => "状态待核实"
            },
            { Enrollment: "UNMANAGED", Reason: null } => "未启用学校更新",
            _ => "状态待核实"
        };
        _lastUpdateRecord = $"学校更新核对于 {DateTimeOffset.Now:MM/dd HH:mm:ss} · {result}";
        GuardUpdateRecord.Text = UpdateRecord;
    }

    internal string GuardDiagnosticSummary()
    {
        var state = RefreshClassroomGuard();
        // Only locally formatted statuses. Never copy control contents, Host messages,
        // identifiers, policy payloads or the user's input.
        var lines = new List<string>
        {
            $"课堂守护　{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "本机后台　" + (_model.HostConnected == true ? "已连接" : "连接待核实"),
            "本机维护　" + MaintenanceMessage,
            UpdateRecord,
            "自动恢复　" + state.Recovery,
            state.Diagnostics,
            "自习唤醒　" + state.Wake
        };
        if (_model.HostConnected == true && _managedStartupReachable == true && _managedStartup is { Managed: true })
        {
            string registration = _managedLoginTask?.Registration switch
            {
                LoginTaskRegistration.Registered => "已登记",
                LoginTaskRegistration.Missing => "缺失",
                LoginTaskRegistration.Disabled => "已禁用",
                LoginTaskRegistration.Conflicting => "登记不匹配",
                _ => "待核实"
            };
            lines.Add($"登录任务　{registration} · {DescribeLoginTaskRun(_managedLoginTask)}");
        }
        if (!state.InMaintenance && _runtimeAlert != null)
            lines.Add(_runtimeAlert + "，请联系学校管理员检查安装和启动任务。");
        lines.Add("网站防护　" + _websiteView.Write);
        lines.Add("Edge 反馈　" + _websiteView.Feedback);
        lines.Add(_websiteView.Details);
        return string.Join(Environment.NewLine, lines);
    }

    private void CopyGuardSummaryClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(GuardDiagnosticSummary());
            GuardCopyResult.Text = "已复制，可发给学校管理员。";
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or
            UnauthorizedAccessException or System.Security.SecurityException)
        {
            GuardCopyResult.Text = "无法访问剪贴板，请稍后重试。";
        }
    }
}
