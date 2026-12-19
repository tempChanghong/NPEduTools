using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal static class AutomaticRecordingReview
{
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
            day ? "结束并跳过" : "结束并关闭"),
            () => available() && current() is { Active: true } live && live.Phase == state.Phase && target.Matches(live.Control),
            () => feedback("录课状态已变化，未提交操作。请重新核对。"),
            () => send(target.SessionId));
        return Task.CompletedTask;
    }
}
