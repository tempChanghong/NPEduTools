using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private static readonly (int Version, string Capability)[] PermissionQueries =
    [
        (7, ClassroomActionAccess.StudyBanjianStatusCapability),
        (5, ClassroomActionAccess.ManualRecordingStatusCapability),
        (4, ClassroomActionAccess.ManualStudyStatusCapability),
        (2, ClassroomActionAccess.SwitchStatusCapability),
        (1, ClassroomActionAccess.StatusCapability)
    ];
    private int _permissionQuery;
    private long _permissionRead;

    private void ClearGuardPermissions()
    {
        ++_permissionRead;
        GuardPermissions.ItemsSource = GuardPermission.Describe(null, 0);
        GuardPermissionHint.Text = _permissionQuery == PermissionQueries.Length
            ? "当前后台不支持查看验证要求，请联系学校管理员更新。"
            : _model.HostConnected == true ? "正在核对验证要求…" : "连接本机后台后，将自动核对各项操作的验证要求。";
    }

    private Task<HostResponse> RequestPermissionSummaryAsync(string capability, CancellationToken token) =>
        HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, Guid.NewGuid(), capability),
            token, StartupElevation.VerifyMaintenanceHost);

    internal async Task RefreshGuardPermissionsAsync(CancellationToken token,
        Func<string, CancellationToken, Task<HostResponse>>? read = null)
    {
        if (!GuardPermissionPanel.IsVisible || _model.HostConnected != true || token.IsCancellationRequested ||
            _permissionQuery == PermissionQueries.Length) return;
        long request = ++_permissionRead;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while (_permissionQuery < PermissionQueries.Length)
            {
                var (version, capability) = PermissionQueries[_permissionQuery];
                var reply = await (read ?? RequestPermissionSummaryAsync)(capability, deadline.Token);
                if (request != _permissionRead || token.IsCancellationRequested) return;
                if (deadline.IsCancellationRequested) break;
                if (reply is { Outcome: "Rejected", ErrorCode: "UnknownCapability" })
                {
                    ++_permissionQuery;
                    continue;
                }
                if (reply is not { Outcome: "Succeeded", NoiseProtection: { } state }) break;
                var rows = GuardPermission.Describe(state, version);
                if (GuardPermissions.ItemsSource is not GuardPermission[] previous || !rows.SequenceEqual(previous))
                    GuardPermissions.ItemsSource = rows;
                GuardPermissionHint.Text = version < 7
                    ? "后台版本较早，部分要求待核实。办理时会重新验证。"
                    : "操作时会重新核对权限。教师 U 盘须经学校授权。如需调整规则，请联系学校管理员。";
                return;
            }
        }
        catch (Exception error) when (IsManagementError(error) || error is InvalidOperationException or
            System.ComponentModel.Win32Exception or ArgumentException or System.Security.SecurityException) { }
        if (request != _permissionRead || token.IsCancellationRequested) return;
        ClearGuardPermissions();
        if (_permissionQuery < PermissionQueries.Length) GuardPermissionHint.Text = "暂时无法核对验证要求，正在重试。";
    }
}
