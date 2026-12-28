using NPEduTools.Contracts;

namespace NPEduTools.App;

// A display-only projection. Never retain the policy, its version or any proof of verification.
internal sealed record GuardPermission(string Action, string Requirement)
{
    private const string Unknown = "待核实";
    internal static GuardPermission[] Describe(NoiseProtectionState? state, int version) =>
    [
        new("切换课堂模式", Rule(state, "switch-classroom-mode", version >= 2)),
        new("开始或预约手动自习", Rule(state, "start-manual-study", version >= 4)),
        new("开始手动录课", Rule(state, "start-manual-recording", version >= 5)),
        new("自习中打开班笺", Rule(state, "open-study-banjian", version >= 7)),
        new("停止学校定时监测", Rule(state, "stop", version >= 1)),
        new("退出后台", Rule(state, "maintenance", version >= 1))
    ];

    private static string Rule(NoiseProtectionState? state, string purpose, bool supported)
    {
        if (state == null || !supported) return Unknown;
        if (purpose == "stop" && !state.Protected) return "当前没有学校定时监测";
        if (state.ClassroomPolicy is { } policy && string.IsNullOrWhiteSpace(policy.Version)) return Unknown;
        string mode = ClassroomActionAccess.Mode(state, purpose);
        if (purpose == "maintenance" && (state.ManagedBackgroundPolicyPending ||
            state.ManagedBackground && mode is "default" or "allow"))
            return "学校托管，退出条件待核实";
        if (purpose == "open-study-banjian" && mode is not ("default" or "allow" or "password"))
            mode = "deny";
        // Match NoiseManagementDialog: a scheduled session's default interruption
        // credential does not apply to manual starts or opening the homework board.
        if (mode == "default" && purpose is "start-manual-study" or "start-manual-recording" or "open-study-banjian")
            return "无需额外验证";
        if (mode == "deny") return "学校暂不允许在本机操作";
        if (mode is not ("default" or "allow" or "password" or "usb" or "either" or "both")) return Unknown;
        if (ClassroomActionAccess.Blocked(state, mode, purpose) is { } blocked)
            return blocked;
        return mode switch
        {
            "default" when state.Protected => state.ManagementSource == "School" ? "本班管理口令" : "本机管理口令",
            "default" or "allow" => "无需额外验证",
            "password" => "本班管理口令",
            "usb" => "教师 U 盘",
            "either" when !state.Configured => "请用教师 U 盘，本班口令暂不可用",
            "either" => "本班管理口令或教师 U 盘，任选一种",
            "both" => "本班管理口令和教师 U 盘，两项都需要",
            _ => Unknown
        };
    }
}
