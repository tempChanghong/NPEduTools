using System.Text.Json;
using System.Text.Json.Serialization;
using NPEduTools.Contracts;

namespace NPEduTools.Core;

public sealed record RestoredRecordingSkip(RecordingExecution Skipped, DateTimeOffset RestoredAt);

public sealed record RecordingLedgerDocument(int Version, RecordingExecution[] Entries, DateOnly? SkipDate = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, string>? ExpectedRecoveryDirectories { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RestoredRecordingSkip[]? RestoredSkips { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? ArchivedThrough { get; init; }
    [JsonIgnore] public int StoredBytes { get; init; }

    // Outstanding reviews must expire on a new skip or a service restart.
    [JsonIgnore] public Guid DayRevision { get; init; } = Guid.NewGuid();
}

/// <summary>Single Host writer. Flush + atomic replacement commits each start intent before any recorder command.</summary>
public sealed partial class RecordingExecutionLedger(string path)
{
    public RecordingLedgerDocument Document { get; private set; } = new(1, []);
    public void Load()
    {
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("执行账本过大，自动录制已停用。");
        var doc = JsonSerializer.Deserialize<RecordingLedgerDocument>(File.ReadAllBytes(path));
        if (doc is not { Version: 1, Entries.Length: <= 4096 } || doc.ExpectedRecoveryDirectories is { Count: > 4096 } ||
            doc.Entries.Any(e => e is null || string.IsNullOrEmpty(e.Key) ||
            e.Key.Length > 256 || e.Subject is null or { Length: > 256 } || e.End <= e.Start || e.SessionId == Guid.Empty ||
            e.Start.Offset != TimeSpan.Zero || e.End.Offset != TimeSpan.Zero || DateOnly.FromDateTime(e.Start.Date) != e.Date ||
            DateOnly.FromDateTime(e.End.Date) != e.Date || (e.Fixed ? e.ProfileId != Guid.Empty : e.ProfileId == Guid.Empty) ||
            e.Reason is null or { Length: > 2000 } || e.OutputFile is { Length: > 2048 } || e.RecoveryDirectory is { Length: > 2048 } ||
            e.SkipReceipt is { } receipt && (e.Phase != "Skipped" || !RecordingContract.IsUpcomingTarget(receipt.Occurrence) ||
                !e.Fixed && receipt.ProfileId != e.ProfileId) ||
            e.Phase is not ("Starting" or "Recording" or "Paused" or "Finalizing" or "Recorded" or "Skipped" or "Missed" or "Conflict" or "Failed" or "Interrupted" or "Unconfirmed")) ||
            doc.Entries.Select(e => e.SessionId).Distinct().Count() != doc.Entries.Length || doc.Entries.Select(e => e.Key).Distinct().Count() != doc.Entries.Length)
            throw new InvalidDataException("执行账本损坏或版本未知，原文件已保留。");
        if (doc.RestoredSkips is { } restored &&
            (restored.Length > 4096 || restored.Any(r => r?.Skipped is not { Phase: "Skipped", SkipReceipt: { } receipt } e ||
                !RecordingContract.IsUpcomingTarget(receipt.Occurrence) || e.SessionId == Guid.Empty ||
                string.IsNullOrEmpty(e.Key) || e.Key.Length > 256 || e.Date != DateOnly.FromDateTime(r.RestoredAt.Date) ||
                (!e.Fixed && e.ProfileId != receipt.ProfileId)) ||
             restored.Select(r => r.Skipped.SessionId).Concat(doc.Entries.Select(e => e.SessionId)).Distinct().Count() !=
                restored.Length + doc.Entries.Length))
            throw new InvalidDataException("跳过录课的撤销记录无效，原文件已保留。");
        Document = doc = doc with { StoredBytes = (int)new FileInfo(path).Length };
        var recovered = doc.Entries.Select(DescribeRestart).ToArray();
        if (!recovered.SequenceEqual(doc.Entries)) Commit(doc with { Entries = recovered });
    }

    private static RecordingExecution DescribeRestart(RecordingExecution entry)
    {
        // Older Hosts recorded these specific transport errors as failures.
        if (entry is { Phase: "Failed", Reason: "录制状态连接提前结束；当前状态未确认，请检查输出文件和保留片段。录制器将按截止或租约结束。"
            or "录制状态连接中断，录制器将按截止或租约结束。" })
            return entry with { Phase = "Unconfirmed", OutputFile = null };
        string? diagnostic = entry.Phase switch
        {
            "Starting" => "后台重启，尚未收到开录确认。",
            "Recording" or "Paused" => "后台重启，未确认本次录制结果。",
            "Finalizing" => "后台重启，未收到保存结果。",
            _ => null
        };
        if (diagnostic is not null)
            return entry with { Phase = "Interrupted", Reason = AppendDiagnostic(entry.Reason, diagnostic) };
        if (entry is { Phase: "Interrupted", Reason: "后台上次未确认完成；原会话由租约结束。保留片段，不自动重试。" })
            return entry with { Reason = "后台上次未确认录制结果。" };
        return entry;
    }

    public static string AppendDiagnostic(string previous, string diagnosis)
    {
        if (diagnosis.Length >= 2000) return diagnosis[..2000];
        if (string.IsNullOrWhiteSpace(previous)) return diagnosis;
        return previous[..Math.Min(previous.Length, 1999 - diagnosis.Length)] + " " + diagnosis;
    }

    public string? RecoveryHint(RecordingExecution entry) =>
        Document.ExpectedRecoveryDirectories?.TryGetValue(entry.SessionId, out var path) == true && path is { Length: > 0 and <= 2048 }
            ? path : entry.RecoveryDirectory;

    public bool Contains(Guid profile, PlannedRecording p, PlannedRecording[]? plans = null) =>
        DateOnly.FromDateTime(p.Lesson.Start.Date) <= Document.ArchivedThrough ||
        Document.Entries.Any(e => p.Fixed ? e.Key == p.Key :
        !e.Fixed && e.ProfileId == profile && (e.Key == p.Key || e.Start < p.Lesson.End && p.Lesson.Start < e.End &&
            !RecordingPlanner.IsDifferentKnownLesson(plans, p, e.Start, e.End)));
    public RecordingExecution Add(Guid profile, DateOnly date, PlannedRecording p, string phase, string reason,
        PlannedRecording[]? plans = null, string? skippedOccurrence = null, string? recordingRoot = null)
    {
        if (skippedOccurrence is not null && (phase != "Skipped" || !RecordingContract.IsUpcomingTarget(skippedOccurrence)))
            throw new InvalidDataException("跳过课次的回执格式无效。");
        if (Contains(profile, p, plans)) throw new InvalidDataException("本次课程已处理。");
        Maintain(date);
        if (Document.Entries.Length >= RecordingContract.LedgerLimit)
            throw new InvalidDataException("录课记录已满，请在录制记录中归档往日记录或核对待恢复的录课。");
        var entry = new RecordingExecution(p.Key, p.Fixed ? Guid.Empty : profile, date, p.Fixed, p.Lesson.Start, p.Lesson.End,
            p.Lesson.Subject, Guid.NewGuid(), phase, reason, SkipReceipt: skippedOccurrence is null ? null : new(skippedOccurrence, profile));
        var expected = Document.ExpectedRecoveryDirectories;
        if (recordingRoot is not null)
        {
            expected = new(expected ?? []);
            expected.Add(entry.SessionId, RecordingSessionEvidence.GetAutomaticDirectory(recordingRoot, entry.SessionId));
        }
        Commit(Document with { Entries = Document.Entries.Append(entry).ToArray(), ExpectedRecoveryDirectories = expected }, reserve: true);
        return entry;
    }
    public void Update(Guid session, string phase, string? reason = null, RecordingState? state = null)
    {
        var old = Document.Entries.Single(e => e.SessionId == session);
        var next = old with { Phase = phase, Reason = reason ?? old.Reason, OutputFile = state?.OutputFile ?? old.OutputFile,
            RecoveryDirectory = state?.RecoveryDirectory ?? old.RecoveryDirectory };
        if (old == next) return;
        var expected = phase is "Recorded" or "Missed"
            ? WithoutRecoveryHint(session) : Document.ExpectedRecoveryDirectories;
        Commit(Document with { Entries = Document.Entries.Select(e => e.SessionId == session ? next : e).ToArray(), ExpectedRecoveryDirectories = expected });
    }
    public void WithdrawUnsentStart(Guid session)
    {
        var entry = Document.Entries.Single(e => e.SessionId == session);
        if (entry is not { Phase: "Starting", OutputFile: null, RecoveryDirectory: null })
            throw new InvalidOperationException("只有确定未发给录制器的启动意图可以撤回。");
        Commit(Document with { Entries = Document.Entries.Where(e => e.SessionId != session).ToArray(),
            ExpectedRecoveryDirectories = WithoutRecoveryHint(session) });
    }
    private Dictionary<Guid, string>? WithoutRecoveryHint(Guid session)
    {
        var expected = Document.ExpectedRecoveryDirectories;
        if (expected?.ContainsKey(session) != true) return expected;
        var remaining = new Dictionary<Guid, string>(expected);
        remaining.Remove(session);
        return remaining.Count == 0 ? null : remaining;
    }
    // Keep the receipt for replay protection without blocking Contains() or reusing the execution key.
    public void RestoreSkip(RecordingExecution skipped, DateTimeOffset at)
    {
        if (skipped is not { Phase: "Skipped", SkipReceipt: not null } || !Document.Entries.Contains(skipped) ||
            skipped.Date != DateOnly.FromDateTime(at.Date))
            throw new InvalidOperationException("这节课的跳过记录已变化，请重新核对。");
        Maintain(skipped.Date);
        var history = Document.RestoredSkips ?? [];
        if (history.Length >= 4096) throw new InvalidDataException("撤销记录已满，未恢复本节录课。");
        Commit(Document with
        {
            Entries = Document.Entries.Where(e => e.SessionId != skipped.SessionId).ToArray(),
            RestoredSkips = [.. history, new(skipped, at)]
        }, reserve: HasPendingRecording);
    }

    private bool HasPendingRecording => Document.Entries.Any(e => e.Phase is "Starting" or "Recording" or "Paused" or "Finalizing");
    public void SkipDate(DateOnly? date) => Commit(Document with { SkipDate = date, DayRevision = Guid.NewGuid() },
        reserve: date.HasValue && HasPendingRecording);
    private void Commit(RecordingLedgerDocument next, bool reserve = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        // One recorder can be in flight. Leave room for two escaped paths, diagnostics and a skip receipt.
        if (bytes.Length > RecordingContract.LedgerByteLimit - (reserve ? 64 * 1024 : 0))
            throw new InvalidDataException("录课记录空间不足，请在录制记录中归档往日记录。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { file.Write(bytes); file.Flush(true); }
        File.Move(path + ".tmp", path, true);
        Document = next with { StoredBytes = bytes.Length };
    }
}
