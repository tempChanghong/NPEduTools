using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal static class AutomaticRecordingReview
{
    internal static void ResumeDay(WorkspaceReview review, Button source, FrameworkElement overview,
        DateOnly date, RecordingDayResume resume, Func<bool> current, Action<string> feedback, Func<Task> accept) =>
        review.Open(source, overview, new(
            "恢复今天的自动录课？",
            $"学校日期 · {date:yyyy年M月d日}",
            (resume.First is { } first ? $"首节 · {first.Start:HH:mm}–{first.End:HH:mm} {first.Subject}" : "今天暂无可录课次") +
                "\n单独跳过的课次保持不变。",
            "如果现在仍在录制时段，可能立即开始录课。",
            "恢复今天"), current, () => feedback("学校日期或录课状态已变化，请重新核对。"), accept);

    internal static void ReviewStop(WorkspaceReview review, Button source, FrameworkElement overview,
        RecordingClient client, Action<string> feedback)
    {
        var state = client.State;
        if (!client.StateAvailable || !state.Active || state.Busy || state.Control is not { } target ||
            target.SessionId == Guid.Empty)
        {
            feedback("无法确认本场录课，请核对录课状态后重试。");
            return;
        }

        review.Open(source, overview, new(
            "停止并保存本场录课？",
            HomeRecordingPresentation.Owner(state) + (state.Phase == "Paused" ? "已暂停" : "进行中"),
            target.Owner == "Automatic" ? "只结束本场，后续自动录课安排不变。" : "停止后无法续录本场。",
            "将尝试保存视频。请留意保存结果。",
            "停止并保存", Destructive: true),
            () => client.StateAvailable && client.State is { Active: true, Busy: false } live &&
                live.Phase == state.Phase && target.Matches(live.Control),
            () => feedback("录课状态已变化，未提交停止请求。请重新核对。"),
            () => client.SendAsync("stop"));
    }

    internal static string SkipDayLabel(RecordingState? state) =>
        state is { Active: true, Control: { Owner: "Automatic", SessionId: var session } } && session != Guid.Empty
            ? "跳过今天的自动录课…" : "跳过今天的自动录课";

    // Both actions can stop an automatic recording. A manual recording must keep running.
    internal static Task RequestAsync(WorkspaceReview review, Button source, FrameworkElement overview,
        string action, RecordingState state, Func<bool> available, Func<RecordingState?> current,
        Action<string> feedback, Func<Guid, Task> send)
    {
        if (!available()) return Task.CompletedTask;
        if (!state.Active || state.Control?.Owner == "Manual") return send(Guid.Empty);
        if (state.Control is not { Owner: "Automatic" } target || target.SessionId == Guid.Empty)
        {
            feedback("无法确认本场录课的来源，请先核对录课状态。");
            return Task.CompletedTask;
        }

        bool day = action == "skip-day";
        review.Open(source, overview, new(
            day ? "跳过今天的自动录课？" : "结束本场并关闭自动录课？",
            state.Phase == "Paused" ? "本场自动录课已暂停" : "正在自动录课",
            day ? "今天余下的自动录课将跳过。\n以学校时间为准，其他日期不受影响。" : "计划保留，重新开启后才会按计划录课。",
            "本场会立即停止，并尝试保存视频。",
            day ? "结束并跳过" : "结束并关闭", Destructive: true),
            () => available() && current() is { Active: true } live && live.Phase == state.Phase && target.Matches(live.Control),
            () => feedback("录课状态已变化，未提交操作。请重新核对。"),
            () => send(target.SessionId));
        return Task.CompletedTask;
    }
}
