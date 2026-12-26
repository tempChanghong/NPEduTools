using NPEduTools.Contracts;

namespace NPEduTools.App;

internal static class ManualStudyPresentation
{
    internal static string StartSummary(ManualStudyCommand command)
    {
        var start = command.StartUtc?.ToLocalTime();
        string from = start is { } time ? $"{time:yyyy-MM-dd HH:mm}" : "立即开始";
        string until = command.EndUtc?.ToLocalTime() switch
        {
            null => "手动结束（最长 3 小时）",
            { } end when start is { } first && end.Date == first.Date => $"{end:HH:mm}",
            { } end when start is { } first && end.Date == first.Date.AddDays(1) => $"次日 {end:HH:mm}",
            { } end => $"{end:yyyy-MM-dd HH:mm}"
        };
        string period = $"{from} – {until}";
        if (command.EndUtc - command.StartUtc is { } duration && duration.TotalMinutes is > 0 and <= 180)
            return $"{period}　·　{duration.TotalMinutes:0} 分钟";
        return period;
    }

    internal static string Heading(ManualStudyState? state) => state?.State switch
    {
        "Idle" => "开始一节手动自习",
        "Waiting" => "手动自习已预约",
        "Preparing" => "手动自习即将开始",
        "Starting" => "手动自习正在启动",
        "Active" => "手动自习进行中",
        "Stopping" => "正在结束手动自习",
        "Ended" or "Stopped" => "手动自习已结束",
        "Cancelled" when state.Reason is "CancelledBeforeStart" or "ScheduledTakeover" or "ClassroomTransition" or "CLASSROOM_POLICY_CHANGED" => "自习预约已取消",
        "Cancelled" => "手动自习未开始",
        "Interrupted" => "手动自习已中断",
        _ => "手动会话状态待确认"
    };

    internal static string LastResult(ManualStudyState state)
    {
        if (state.State == "Idle") return "";
        if (state is { State: "Cancelled", Reason: "CancelledBeforeStart" })
            return state.StartUtc is { } start ? $"上次预约已取消 · 原定 {start.ToLocalTime():MM-dd HH:mm} 开始" : "上次预约已取消";

        string outcome = state.State switch
        {
            "Ended" or "Stopped" => "上次自习已结束",
            "Interrupted" => "上次自习已中断",
            _ => "上次预约未开始"
        };
        string ended = state.State is "Ended" or "Stopped" && state.EndUtc is { } end
            ? $" · 实际结束 {end.ToLocalTime():MM-dd HH:mm}" : "";
        return $"{outcome}{ended}" + (Reason(state) is { } reason ? $" · {reason}" : "");
    }

    internal static string Details(ManualStudyState? state)
    {
        if (state is null) return "";
        var lines = new List<string>();
        bool scheduled = state.State is "Waiting" or "Preparing" or "Cancelled";
        if (state.StartUtc is { } start)
            lines.Add($"{(scheduled ? "预约开始" : "开始时间")}　{start.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (state.EndUtc is { } end && state.State != "Interrupted")
        {
            bool ended = state.State is "Ended" or "Stopped";
            string label = ended ? "实际结束" : state.HasPlannedEnd ? "计划结束" : "最晚结束";
            string limit = !ended && !state.HasPlannedEnd ? "（三小时上限）" : "";
            lines.Add($"{label}　{end.ToLocalTime():yyyy-MM-dd HH:mm}{limit}");
        }
        if (state.State is "Waiting" or "Preparing") lines.Add("尚未开始采集。");
        if (state.State == "Starting") lines.Add("正在等待麦克风采样。");
        if (Reason(state) is { } reason) lines.Add(reason);
        return string.Join("\n", lines);
    }

    private static string? Reason(ManualStudyState state) => state.Reason switch
    {
        "UserEnded" when state.State == "Stopping" => "老师已请求结束。",
        "UserEnded" => "老师主动结束了这节自习。",
        "PlannedEnd" => "已到指定的结束时间。",
        "ThreeHourLimit" => "已到手动自习的三小时上限。",
        "CancelledBeforeStart" => "预约已在开始前取消。",
        "CLASSROOM_POLICY_CHANGED" => "发起时的学校授权已变化。请重新核对本班权限并预约。",
        "ClassroomTransition" when state.State == "Cancelled" => "预约开始时正在切换课堂模式。",
        "ClassroomTransition" when state.State == "Stopping" => "正在切换课堂模式，手动自习即将结束。",
        "ClassroomTransition" => "手动自习因切换课堂模式结束。",
        "ScheduledTakeover" when state.State == "Cancelled" => "预约开始时，学校定时自习优先。",
        "ScheduledTakeover" when state.State == "Stopping" => "正在交给学校定时自习。",
        "ScheduledTakeover" => "学校定时自习已接管。",
        "SCHEDULE_PRIORITY" => "学校定时自习优先，此次手动自习未启动。",
        "MissedStart" => "预约时段已过。",
        "CaptureFault" => "麦克风采集中断。",
        "BackgroundExit" or "NoiseStopping" => "本机后台已退出或正在退出。",
        "SESSION_CHANGED" or "NoiseStateChanged" => "后台的采集会话已变更。",
        "MANUAL_REPORT_STORE_UNAVAILABLE" => "本机报告文件保存失败。",
        "EQUIPMENT_LOCKED" => "学校已锁定采集设备。",
        "MicrophoneNotConfigured" => "请先选择并保存麦克风。",
        "NoiseBusy" => "麦克风正在使用中。",
        "NoiseCleanupRequired" => "麦克风尚未释放，请检查后台状态。",
        "NoiseConfigurationUnavailable" => "麦克风设置保存失败。",
        null or "" => null,
        _ => "请核对本机后台状态。"
    };
}
