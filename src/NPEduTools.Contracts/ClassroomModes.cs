namespace NPEduTools.Contracts;

public sealed record ClassroomModeCommand(string Target, bool SwitchRunning = false, bool ExamWorkSaved = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? StopAutomaticSession = null);
public sealed record ClassroomRuntimeIntent(string Target, ClassroomStartupSnapshot Startup, DateTimeOffset StartupCheckedAt, string Step = "Prepare");
public sealed record ClassroomStartupSnapshot(string ClassIslandPath, long ClassIslandRevision,
    bool ClassIslandEnabled, string ExamAwarePath, long ExamAwareRevision, bool ExamAwareEnabled);
public sealed record ClassroomModeRecovery(string PreviousMode, bool PreviousPause, ClassroomStartupSnapshot Startup);
public sealed record ClassroomModeState(long Revision = 0, string Mode = "Unconfigured", string Phase = "Idle",
    bool AutomaticPaused = false, string Message = "尚未设置课堂模式。", ClassroomStartupSnapshot? Actual = null,
    DateTimeOffset? CheckedAt = null, bool? MatchesMode = null, ClassroomModeRecovery? Recovery = null,
    Guid[]? RecentRequests = null, ClassroomRuntimeIntent? Runtime = null)
{
    public bool Busy => Phase is "Checking" or "Switching" or "Running";
}
