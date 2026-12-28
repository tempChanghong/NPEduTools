using NPEduTools.Contracts;

namespace NPEduTools.App;

internal sealed record WebsiteGuardPresentation(string Source, string Period, string Write, string Feedback,
    string Details, string? Alert = null)
{
    internal static WebsiteGuardPresentation Describe(WebsitePolicySummary? state, DateTimeOffset? lastCheck = null)
    {
        if (state is null)
            return new("暂未核实", "暂未核实", "暂时无法从本机后台核对网站规则。", "暂未核实",
                lastCheck is { } time ? $"上次本机核对　{Local(time)}" : "暂无核对记录。");
        if (state.Result == "UNBOUND")
            return new("尚未连接学校", "待学校连接后核对。", "暂无学校规则可核对。", "暂无反馈", "可在「学校互联」查看配对状态。");
        if (state.Result == "NOT_RECEIVED")
            return new("尚未收到学校规则", "待收到规则后核对。", "暂未核实", "暂无反馈", "等待学校同步网站规则。");
        if (state.Result == "RECEIVED_NOT_APPLIED")
            return new("已收到学校规则", "暂未核实", "本次规则尚未应用。", "暂未核实", DetailsFor(state));
        if (state.Source is not ("GRADE" or "CLASS" or "NONE") || state.CheckedUtc == null ||
            state.Total is < 0 or > 24 || state.Always < 0 || state.Always > state.Active || state.Active > state.Total ||
            state.Installed < 0 || state.Installed > state.Active || state.Confirmed < 0 || state.Confirmed > state.Installed ||
            state.Source == "NONE" && state.Total != 0 || state.Confirmed > 0 && state.ObservedUtc == null ||
            state.Result == "WRITTEN_PENDING" && (state.Active == 0 || state.Installed != state.Active) ||
            state.Result == "CLEARED_PENDING" && state.Active != 0)
            return Describe(null, lastCheck);

        string source = state.Source switch
        {
            "GRADE" => "年级规则",
            "CLASS" => "本班规则",
            _ => "学校未指定限制网站"
        };
        if (state.Source != "NONE") source += $" · 共 {state.Total} 个网站";
        if (state.ReceivedUtc == null) source += "（本机记录）";
        string? write = state.Result switch
        {
            "WRITTEN_PENDING" => $"已写入 {state.Installed} 个网站的规则。",
            "CLEARED_PENDING" => "学校的网站限制已从本机清除，等待 Edge 确认。",
            "CONFLICT" => $"与本机其他策略冲突，已写入 {state.Installed} 个网站的规则。请联系维护人员。",
            "FAILED" => "写入或核对失败。请联系维护人员检查本机策略。",
            _ => null
        };
        if (write == null) return Describe(null, lastCheck);
        string feedback = state switch
        {
            { Result: "CLEARED_PENDING" } => "尚未确认 Edge 已解除限制。",
            { Installed: 0 } => "暂无可核实的拦截反馈。",
            { Confirmed: 0, ObservedUtc: not null } => "近 5 分钟未收到新的拦截反馈。",
            { Confirmed: 0 } => "等待 Edge 确认。尚未观察到拦截。",
            _ when state.Confirmed == state.Active => $"近 5 分钟内，{state.Active} 个网站均有拦截反馈。",
            _ => $"近 5 分钟内，{state.Confirmed} 个网站有拦截反馈，另有 {state.Active - state.Confirmed} 个待确认。"
        };
        string? alert = state.Result switch
        {
            "CONFLICT" => "网站规则与本机其他策略冲突",
            "FAILED" => "网站规则写入或核对失败",
            _ => null
        };
        return new(source, PeriodFor(state), write, feedback, DetailsFor(state), alert);
    }

    private static string PeriodFor(WebsitePolicySummary state)
    {
        if (state.Total == 0) return "没有需要按时段执行的规则。";
        if (state.Total == state.Always) return "全部为全天规则，课间也适用。";
        string? period = state.Phase switch
        {
            "LESSON" => "上课",
            "BREAK" => "课间",
            "AFTER_SCHOOL" => "放学后",
            "NO_ACTIVE_PERIOD" => "无课时段",
            _ => null
        };
        string reason = period != null
            ? state.Held ? $"课表连接中断，暂时沿用上次时段（{period}）。" : $"现在是{period}。"
            : state.Phase == "UNAVAILABLE" ? state.UnavailableBehavior switch
            {
                "BLOCK" => "学校时间不可用，按学校预设限制分时网站。",
                "ALLOW" => "学校时间不可用，按学校预设放行分时网站。",
                _ => "暂未核实时段。"
            } : "暂未核实时段。";
        int timed = state.Active - state.Always;
        if (state.Always == 0)
            return reason + (timed == 0 ? "当前没有适用的网站规则。" : $"按时段限制 {timed} 个网站。");
        return reason + $"{state.Always} 个网站全天受限" +
            (timed == 0 ? "。" : $"，另有 {timed} 个在此时段受限。");
    }

    private static string Local(DateTimeOffset value) => value.ToLocalTime().ToString("MM/dd HH:mm:ss");
    private static string DetailsFor(WebsitePolicySummary state) => string.Join("\n", new[]
    {
        state.ReceivedUtc is { } received ? $"收到学校规则　{Local(received)}" : "本次连接尚未核实学校最新规则。",
        state.CheckedUtc is { } check ? $"本机核对　{Local(check)}" : null,
        state.ObservedUtc is { } observed ? $"最近拦截反馈　{Local(observed)}" : null
    }.Where(line => line != null));
}
