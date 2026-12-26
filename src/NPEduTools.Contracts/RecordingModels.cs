using System.Text.Json;
using System.Text.Json.Serialization;

namespace NPEduTools.Contracts;

public sealed record RecordingDisplay(string Id, string Label, int Left, int Top, int Width, int Height, bool Primary);
public sealed record RecordingDevice(string Id, string Label,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsDefault = false);
public sealed record RecordingEnvironment(bool Ready, string? Error, RecordingDisplay[] Displays,
    RecordingDevice[] Microphones, RecordingDevice[] Speakers);
// Optional stdout receipt for --recover-partial on exit 4. Older clients still read stderr.
public sealed record RecordingRecoveryFailure(int Version, string Code, int Total, string[] Parts)
{
    public const int PreviewLimit = 24;
}
public sealed record RecordingOptions(string Display, string OutputDirectory, int FramesPerSecond = 8,
    int MaximumHeight = 1080, bool SystemAudio = true, bool Microphone = true,
    string SpeakerId = "default", string MicrophoneId = "default",
    int MaximumMegabytesPerHour = RecordingContract.DefaultMaximumMegabytesPerHour);
public sealed record RecorderControl(string Owner, Guid SessionId, string OccurrenceId, long HardDeadline, long LeaseDeadline)
{
    public bool Matches(RecorderControl? other) => other is not null && Owner == other.Owner && SessionId == other.SessionId && OccurrenceId == other.OccurrenceId;
}
public sealed record RecorderCommand(string Action, RecordingOptions? Options = null, RecorderControl? Control = null, Guid? ClientId = null);
// For disable/skip-day, SessionId pins the reviewed automatic recording. Empty means none, null is an unguarded legacy command.
public sealed record AutomaticRecordingCommand(string Action, Guid ClientId, RecordingOptions? Options = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedOccurrence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaximumMegabytesPerHour = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? ExpectedDate = null);
public sealed record RecordingSkipReceipt(string Occurrence, Guid ProfileId);
public sealed record RecordingExecution(string Key, Guid ProfileId, DateOnly Date, bool Fixed, DateTimeOffset Start,
    DateTimeOffset End, string Subject, Guid SessionId, string Phase, string Reason, string? OutputFile = null, string? RecoveryDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingSkipReceipt? SkipReceipt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasRecoverableParts { get; init; }
}
public sealed record UpcomingRecording(string Subject, DateTimeOffset Start, DateTimeOffset End, string ClockSource = "ClassIsland",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SkipTarget = null);
public sealed record RecordingDayResume(string Target, UpcomingRecording? First);
public sealed record RecordingLedgerStatus(DateOnly? SchoolDate, int Entries, int Restored, int Bytes,
    int Archivable, Dictionary<string, string> FixedPhases, bool Complete, bool ArchiveFailed = false);
public sealed record AutomaticRecordingState(bool Enabled, Guid ClientId, string Message, DateOnly? SkipDate,
    RecordingExecution[] Recent, string? Error = null, bool SuspendedByMode = false, UpcomingRecording? Next = null, string NextState = "Unknown",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingDayResume? Resume = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingExecution[]? OlderSkips = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingLedgerStatus? Ledger = null);
public sealed record RecordingState(string Phase, string Message, double Seconds = 0, long Frames = 0,
    long Bytes = 0, long DroppedFrames = 0, long AudioOverruns = 0, string? OutputFile = null,
    string? RecoveryDirectory = null, string? Error = null, RecorderControl? Control = null)
{
    public bool Active => Phase is "Starting" or "Recording" or "Pausing" or "Paused" or "Saving";
    public bool Busy => Phase is "Starting" or "Pausing" or "Saving";
}

public static class RecordingContract
{
    public static Guid? InterruptibleAutomaticSession(RecordingState? state) =>
        state is { Active: true, Phase: not "Saving", Control: { Owner: "Automatic" } control } ? control.SessionId : null;

    public const int DefaultMaximumMegabytesPerHour = 1000;
    public const string UpdateNextOptions = "update-next-options";
    public const string CheckNextOptions = "check-next-options";
    public const string SetBitrateBudgetAction = "set-bitrate-budget";
    public const string ReadRestoreOptions = "read-restore-options";
    public const string ReadPlanStatus = "read-plan-status";
    public const string ArchiveHistory = "archive-history";
    public const int LedgerLimit = 4096;
    public const int LedgerByteLimit = 4 * 1024 * 1024;
    public const string RestoreSkippedLesson = "restore-skipped-lesson";
    public const string ResumeSkippedDay = "resume-skipped-day";
    public const string SkipPlannedUpcoming = "skip-planned-upcoming";
    public const int RecorderBusyExitCode = 3;
    public static RecordingState RecorderBusyStartupState { get; } =
        new("Failed", "已有微课录制进程", Error: "请先停止已有录制。");
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static bool IsRecordingBudget(int maximumMegabytesPerHour) => maximumMegabytesPerHour is 500 or 1000 or 1500 or 2000;
    public static bool IsUpcomingTarget(string? target) => target is { Length: 64 } && target.All(char.IsAsciiHexDigit);
    public static void ValidateState(RecordingState state)
    {
        // This is transport validation, not a recording-duration policy. Keep
        // empty messages and unowned idle/error snapshots compatible.
        if (state.Phase is not ("Idle" or "Starting" or "Recording" or "Pausing" or "Paused" or "Saving" or "Saved" or "Failed" or "Unconfirmed") ||
            state.Message is null || !double.IsFinite(state.Seconds) || state.Seconds < 0 ||
            state.Seconds >= TimeSpan.MaxValue.TotalSeconds || state.Frames < 0 || state.Bytes < 0 ||
            state.DroppedFrames < 0 || state.AudioOverruns < 0)
            throw new InvalidDataException("录制状态格式无效；当前状态未确认。");
    }
    public static string? Validate(RecordingOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Display) || options.Display.Length > 256) return "请选择要录制的屏幕。";
        if (options.FramesPerSecond is not (8 or 15)) return "帧率请选择 8 或 15。";
        if (options.MaximumHeight is not (720 or 1080)) return "画质请选择 720p 或 1080p。";
        if (!IsRecordingBudget(options.MaximumMegabytesPerHour)) return "每小时录制体积请选择 0.5、1、1.5 或 2 GB。";
        if (string.IsNullOrWhiteSpace(options.OutputDirectory) || options.OutputDirectory.Length > 1024 ||
            !Path.IsPathFullyQualified(options.OutputDirectory) || options.OutputDirectory.Any(char.IsControl)) return "请选择完整的保存目录。";
        if (string.IsNullOrWhiteSpace(options.SpeakerId) || options.SpeakerId.Length > 1024 ||
            string.IsNullOrWhiteSpace(options.MicrophoneId) || options.MicrophoneId.Length > 1024) return "音频设备选项无效。";
        return null;
    }
    public static (int Width, int Height) OutputSize(int width, int height, int maximumHeight)
    {
        if (width < 2 || height < 2 || width > 8192 || height > 8192 || (long)width * height > 33554432)
            throw new ArgumentOutOfRangeException(nameof(width), "采集区域尺寸不受支持。");
        double scale = Math.Min(1, Math.Min(maximumHeight / (double)height, maximumHeight * 16.0 / 9 / width));
        return (Math.Max(2, (int)(width * scale) / 2 * 2), Math.Max(2, (int)(height * scale) / 2 * 2));
    }
}
