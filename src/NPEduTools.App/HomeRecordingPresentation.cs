using NPEduTools.Contracts;

namespace NPEduTools.App;

internal sealed record AutomaticRecordingNotice(string Title, string Detail, string Brush, bool NeedsAction = false);

internal static partial class HomeRecordingPresentation
{
    public static (string Text, string Mark, string Brush) Phase(string phase, bool confirmed) => (confirmed ? phase : "") switch
    {
        "Idle" => ("准备录制", "○", "TeacherMutedBrush"),
        "Starting" => ("准备中", "…", "TeacherProgressBrush"),
        "Recording" => ("录制中", "●", "TeacherRecordingBrush"),
        "Pausing" => ("暂停中", "…", "TeacherWarningBrush"),
        "Paused" => ("已暂停", "Ⅱ", "TeacherWarningBrush"),
        "Saving" => ("保存中", "…", "TeacherProgressBrush"),
        "Saved" => ("已保存", "✓", "TeacherSuccessBrush"),
        "Unconfirmed" => ("结果待核对", "?", "TeacherWarningBrush"),
        "Failed" => ("未完成", "!", "TeacherErrorBrush"),
        _ => ("状态未知", "?", "TeacherMutedBrush")
    };

    internal static string Owner(RecordingState state) => state.Control?.Owner switch
    {
        "Automatic" => "自动录课", "Manual" => "手动录课", _ => "来源待确认"
    };

    public static string Detail(RecordingState state, bool confirmed, bool includeOwner = true)
    {
        if (!confirmed) return "录制后台未确认当前状态，等待重新连接。";
        if (!state.Active) return state.Message;
        var clock = TimeSpan.FromSeconds(state.Seconds).ToString(@"hh\:mm\:ss");
        return (includeOwner ? $"{Owner(state)} · " : "") + clock +
            (string.IsNullOrWhiteSpace(state.Message) ? "" : $" · {state.Message}");
    }

    public static string Title(RecordingState state, bool confirmed) => !confirmed ? "录课状态待确认" : state.Phase switch
    {
        "Starting" => "录课准备中", "Recording" => state.Control?.Owner switch
        { "Automatic" => "自动录课进行中", "Manual" => "手动录课进行中", _ => "录课进行中 · 来源待确认" },
        "Paused" => "录课已暂停", "Pausing" => "正在暂停录课", "Saving" => "正在保存录课", "Saved" => "上次录课已保存",
        "Unconfirmed" => "上次录课结果待核对", "Failed" => "上次录课未完成", "Idle" => "当前没有录课任务", _ => "录课状态待确认"
    };
    public static string Action(RecordingState state, bool confirmed) => !confirmed ? "检查录课状态" :
        state.Active ? "管理当前录课" : state.Phase is "Saved" or "Failed" or "Unconfirmed" ? "查看录制结果" : state.Phase == "Idle" ? "立即录课" : "检查录课状态";

    public static AutomaticRecordingNotice? AutomaticNotice(AutomaticRecordingState state, bool confirmed, bool restartNeedsEnable)
    {
        const string quiet = "TeacherMutedBrush";
        const string warning = "TeacherWarningBrush";
        if (!confirmed) return new("自动录课状态待确认", "等待录制后台重新连接。", quiet);

        bool modePaused = state.SuspendedByMode || state.NextState == "Suspended";
        if (state.NextState == "ReviewRequired")
        {
            string detail = string.IsNullOrWhiteSpace(state.Message) ? "请核对学校时间和录课安排后重新开启。" : state.Message;
            if (modePaused) return new("当前模式已暂停自动录课", "暂停仍有效。" + detail, quiet, true);
            return new("自动录课待核对", detail, "TeacherErrorBrush", true);
        }

        if (!state.Enabled && restartNeedsEnable)
        {
            const string detail = "录制后台已重启，原计划保留。请核对后手动开启自动录课。";
            return modePaused
                ? new("当前模式已暂停自动录课", "暂停仍有效。" + detail, quiet, true)
                : new("自动录课需要重新开启", detail, warning, true);
        }

        if (modePaused)
            return new("当前模式已暂停自动录课",
                state.Enabled ? "原计划保留，模式解除后继续按安排执行。" : "原计划保留。总开关未开启，模式恢复后仍需手动开启。", quiet);
        if (state.NextState == "SkippedToday")
            return new("今天余下的自动录课已跳过", "原计划保留，其他日期不受影响。", quiet);
        if (!state.Enabled)
            return new(state.ClientId == Guid.Empty ? "自动录课未开启" : "自动录课已关闭", "计划保留，手动开启后按安排执行。", quiet);
        if (state.NextState == "Recovering")
            return new("正在恢复自动录课",
                string.IsNullOrWhiteSpace(state.Message) ? "原管理窗口重新连接且校时通过后，会按安排自动恢复。" :
                    state.Message + " 条件满足后会按安排自动恢复。", warning);
        if (state.NextState == "ClockPending")
            return new("正在核对学校时间", "ClassIsland 时间确认后，会继续按安排录课。", warning);
        return null;
    }

    public static string Next(AutomaticRecordingState state, bool confirmed)
    {
        if (!confirmed) return "后台尚未确认录课安排";
        if (state.SuspendedByMode || state.NextState == "Suspended") return "当前模式暂停自动录课，计划保留";
        if (state.NextState == "SkippedToday") return "今天余下的自动录课已跳过，计划保留";
        if (state.NextState == "ReviewRequired")
            return string.IsNullOrWhiteSpace(state.Message) ? "自动录课待核对，请检查后重新启用。" : state.Message;
        if (!state.Enabled) return "自动录课未开启；保存安排不会自动开始";
        if (ConfirmedNext(state) is { } next)
            return $"{next.Subject} · {UpcomingTime(next)}";
        return state.NextState switch
        {
            "ClockPending" => "学校时间尚未确认，暂不显示下一项",
            "Recovering" => string.IsNullOrWhiteSpace(state.Message) ? "正在恢复自动录课，等待原窗口和学校时间就绪。" : state.Message,
            "None" => "今天没有剩余的待开始任务",
            "Pending" => "等待后台计算下一项安排",
            _ => "后台未提供可确认的下一项，请查看安排"
        };
    }

    internal static string UpcomingTime(UpcomingRecording next) =>
        $"{next.Start:yyyy-MM-dd HH:mm}–" + (next.Start.Date == next.End.Date ? $"{next.End:HH:mm}" : $"{next.End:yyyy-MM-dd HH:mm}") + " · ClassIsland 时间";

    public static UpcomingRecording? ConfirmedNext(AutomaticRecordingState state) =>
        state is { Enabled: true, SuspendedByMode: false, NextState: "Ready", Next: { ClockSource: "ClassIsland" } next } &&
        !string.IsNullOrWhiteSpace(next.Subject) && next.Start.Offset == TimeSpan.Zero && next.End.Offset == TimeSpan.Zero && next.End > next.Start
            ? next : null;
}
