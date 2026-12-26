using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.Core;

public sealed partial class RecordingExecutionLedger
{
    private volatile bool _archiveFailed;
    private long _retryAfter;

    private static bool CanArchive(RecordingLedgerDocument doc, RecordingExecution entry, DateOnly today) =>
        entry.Date < today && entry.Phase is "Recorded" or "Missed" or "Conflict" or "Skipped" &&
        entry is not { HasRecoverableParts: true } && (entry.Phase == "Recorded" || entry.RecoveryDirectory is null) &&
        doc.ExpectedRecoveryDirectories?.ContainsKey(entry.SessionId) != true;

    // The recent list is used for live reconciliation and teacher actions. A backup never replaces a recovery source.
    private static IEnumerable<RecordingExecution> Candidates(RecordingLedgerDocument doc, DateOnly date) =>
        doc.Entries.SkipLast(20).Where(e => CanArchive(doc, e, date));

    public RecordingLedgerStatus Status(DateOnly? date)
    {
        var doc = Document;
        int count = date is { } today ? Candidates(doc, today).Count() +
            (doc.RestoredSkips?.Count(r => r.Skipped.Date < today) ?? 0) : 0;
        // Bound the opt-in IPC response even if the active file has thousands of fixed lessons.
        var phases = new Dictionary<string, string>();
        bool complete = date.HasValue && !(date <= doc.ArchivedThrough);
        foreach (var entry in doc.Entries.Reverse().Where(e => e.Date == date && e.Fixed))
        {
            if (phases.Count >= 128) { complete = false; break; }
            if (entry.Key.Length > 64 || !entry.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-'))
            { complete = false; continue; }
            phases.Add(entry.Key, entry.Phase);
        }
        return new(date, doc.Entries.Length, doc.RestoredSkips?.Length ?? 0, doc.StoredBytes, count, phases, complete, _archiveFailed);
    }

    private void Maintain(DateOnly date)
    {
        if (Document.Entries.Length < 3072 && (Document.RestoredSkips?.Length ?? 0) < 3072 &&
            Document.StoredBytes < 3 * 1024 * 1024) return;
        if (_archiveFailed && Environment.TickCount64 < _retryAfter &&
            Document.Entries.Length < RecordingContract.LedgerLimit && Document.RestoredSkips?.Length != RecordingContract.LedgerLimit &&
            Document.StoredBytes < RecordingContract.LedgerByteLimit - 128 * 1024) return;
        // An optional backup must not take the remaining usable space out of service.
        try { Archive(date); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _archiveFailed = true;
            _retryAfter = Environment.TickCount64 + 60_000;
        }
    }

    // Called under the Host recorder gate. A failed archive never replaces the live ledger.
    public int Archive(DateOnly today)
    {
        var doc = Document;
        var archived = Candidates(doc, today).ToArray();
        var restored = doc.RestoredSkips ?? [];
        var keep = restored.Where(r => r.Skipped.Date >= today).ToArray();
        int count = archived.Length + restored.Length - keep.Length;
        if (count == 0) return 0;

        string directory = Path.Combine(Path.GetDirectoryName(path)!, "recording-archives");
        Directory.CreateDirectory(directory);
        string backup = Path.Combine(directory, $"before-{today:yyyyMMdd}-{Guid.NewGuid():N}.json");
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(doc);
        string scratch = backup + ".tmp";
        try
        {
            using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(snapshot);
                stream.Flush(flushToDisk: true);
            }
            if (!File.ReadAllBytes(scratch).AsSpan().SequenceEqual(snapshot))
                throw new IOException("归档备份校验失败，原记录未更改。");
            File.Move(scratch, backup);
        }
        catch
        {
            try { File.Delete(scratch); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }

        var ids = archived.Select(e => e.SessionId).ToHashSet();
        // A backwards clock correction must never reopen a date whose markers have been retired.
        var through = archived.Select(e => (DateOnly?)e.Date)
            .Concat(restored.Where(r => r.Skipped.Date < today).Select(r => (DateOnly?)r.Skipped.Date))
            .Append(doc.ArchivedThrough).Max();
        Commit(doc with
        {
            Entries = doc.Entries.Where(e => !ids.Contains(e.SessionId)).ToArray(),
            RestoredSkips = keep.Length == 0 ? null : keep,
            ArchivedThrough = through
        });
        _archiveFailed = false;
        return count;
    }
}
