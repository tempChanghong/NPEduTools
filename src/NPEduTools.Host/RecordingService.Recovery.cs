using System.Diagnostics;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

public sealed partial class RecordingService
{
    private const int RecentExecutionCount = 20;
    private static readonly int[] DefaultEvidenceRetryDelays = [0, 2, 6, 12, 30, 60, 80];
    private static readonly TimeSpan DefaultEvidenceTailInterval = TimeSpan.FromMinutes(5);
    private readonly int[] _evidenceRetryDelays;
    private readonly TimeSpan _evidenceTailInterval;
    private readonly object _recheckGate = new();
    private readonly HashSet<string> _recheckVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _reconciliation;
    private HashSet<Guid> _withRecoverableParts = [];

    private sealed record EvidenceCandidate(RecordingExecution Entry, string Directory, string Volume);
    private sealed record EvidenceResult(EvidenceCandidate Candidate, RecordingSessionFinding Finding);
    private sealed class VolumeScan
    {
        public EvidenceCandidate[] Entries { get; set; } = [];
        public Task<EvidenceResult[]>? Probe { get; set; }
        public int Attempts { get; set; }
        public long NextProbeAt { get; set; }
        public bool PendingRecheck { get; set; }
    }

    private static bool IsResultPending(string phase) => phase is "Interrupted" or "Unconfirmed";
    private static bool CanCheckEvidence(string phase) => IsResultPending(phase) || phase == "Failed";

    private RecordingExecution[] RecentExecutions()
    {
        var withParts = Volatile.Read(ref _withRecoverableParts);
        return _ledger.Document.Entries.TakeLast(RecentExecutionCount).Reverse().Select(entry =>
        {
            if (!CanCheckEvidence(entry.Phase)) return entry;
            if (withParts.Contains(entry.SessionId))
                return entry with
                {
                    OutputFile = null,
                    RecoveryDirectory = _ledger.RecoveryHint(entry),
                    HasRecoverableParts = true,
                    Reason = RecordingExecutionLedger.AppendDiagnostic(entry.Reason, "原会话目录发现保留片段，可打开检查。")
                };
            return IsResultPending(entry.Phase)
                ? entry with { OutputFile = null, RecoveryDirectory = null, HasRecoverableParts = false }
                : entry with { HasRecoverableParts = false };
        }).ToArray();
    }

    internal static string? EvidenceVolume(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        try
        {
            string path = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows())
            {
                if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
                else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 6 && path[5] == ':') path = path[4..];
            }
            return Path.GetPathRoot(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private async Task ReconcileRecordingsAsync(Func<RecordingExecution, RecordingSessionFinding> inspect, CancellationToken token)
    {
        var volumes = new Dictionary<string, VolumeScan>(StringComparer.OrdinalIgnoreCase);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                var candidates = _ledger.Document.Entries.TakeLast(RecentExecutionCount)
                    .Where(entry => CanCheckEvidence(entry.Phase))
                    .Select(entry => _ledger.RecoveryHint(entry) is { } directory && EvidenceVolume(directory) is { } volume
                        ? new EvidenceCandidate(entry, directory, volume) : null)
                    .OfType<EvidenceCandidate>()
                    .GroupBy(candidate => candidate.Volume, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

                foreach (var (volume, scan) in volumes.ToArray())
                {
                    if (scan.Probe is { IsCompleted: true } finished)
                    {
                        scan.Probe = null;
                        if (finished.IsCompletedSuccessfully) await ApplyEvidenceAsync(finished.Result, token);
                        else _ = finished.Exception;
                        if (!candidates.ContainsKey(volume)) scan.PendingRecheck = false;
                        else if (scan.PendingRecheck)
                        {
                            // A recheck arrived while this probe ran. Run exactly one
                            // follow-up probe now instead of waiting for the tail interval.
                            scan.PendingRecheck = false;
                            scan.NextProbeAt = 0;
                        }
                        else scan.NextProbeAt = NextEvidenceProbeAt(scan);
                    }
                    if (!candidates.ContainsKey(volume) && scan.Probe is null) volumes.Remove(volume);
                }

                // Rechecks are coalesced per volume and handled only by this loop, so
                // repeated requests can never run a second concurrent probe on a stalled volume.
                foreach (var volume in DrainEvidenceRechecks())
                {
                    if (!candidates.ContainsKey(volume)) continue;
                    if (!volumes.TryGetValue(volume, out var scan)) volumes[volume] = scan = new();
                    if (scan.Probe is not null) scan.PendingRecheck = true;
                    else scan.NextProbeAt = 0;
                }

                foreach (var (volume, entries) in candidates)
                {
                    if (!volumes.TryGetValue(volume, out var scan)) volumes[volume] = scan = new();
                    // A stuck filesystem holds at most one probe for this volume.
                    if (scan.Probe is not null) continue;
                    if (!scan.Entries.SequenceEqual(entries))
                    {
                        scan.Entries = entries;
                        scan.Attempts = 0;
                        scan.NextProbeAt = 0;
                    }
                    if (Stopwatch.GetTimestamp() < scan.NextProbeAt) continue;
                    scan.Attempts++;
                    scan.Probe = Task.Run(() => entries.TakeWhile(_ => !token.IsCancellationRequested)
                        .Select(candidate => new EvidenceResult(candidate, inspect(candidate.Entry with { RecoveryDirectory = candidate.Directory })))
                        .ToArray(), token);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private long NextEvidenceProbeAt(VolumeScan scan)
    {
        // Keep the short retries for a volume that just appeared, then settle into
        // a low-frequency tail so storage that recovers late is still reconciled.
        TimeSpan delay = scan.Attempts < _evidenceRetryDelays.Length
            ? TimeSpan.FromSeconds(_evidenceRetryDelays[scan.Attempts])
            : _evidenceTailInterval;
        return RecorderDeadline.After(delay);
    }

    private void RequestEvidenceRecheck(string volume)
    {
        lock (_recheckGate) _recheckVolumes.Add(volume);
    }

    private string[] DrainEvidenceRechecks()
    {
        lock (_recheckGate)
        {
            if (_recheckVolumes.Count == 0) return [];
            var volumes = _recheckVolumes.ToArray();
            _recheckVolumes.Clear();
            return volumes;
        }
    }

    private async Task ApplyEvidenceAsync(EvidenceResult[] evidence, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var recent = _ledger.Document.Entries.TakeLast(RecentExecutionCount).ToDictionary(entry => entry.SessionId);
            var withParts = Volatile.Read(ref _withRecoverableParts).Where(recent.ContainsKey).ToHashSet();
            foreach (var (candidate, finding) in evidence)
            {
                if (!recent.TryGetValue(candidate.Entry.SessionId, out var entry) || entry.Key != candidate.Entry.Key ||
                    !CanCheckEvidence(entry.Phase) || _ledger.RecoveryHint(entry) != candidate.Directory)
                    continue;

                if (finding.HasParts) withParts.Add(entry.SessionId);
                else withParts.Remove(entry.SessionId);
                if (!IsResultPending(entry.Phase) || finding.VerifiedOutput is not { } output || finding.VerifiedBytes <= 0) continue;

                var saved = new RecordingState("Saved", "已找回原会话的 MP4", Bytes: finding.VerifiedBytes,
                    OutputFile: output, RecoveryDirectory: candidate.Directory);
                try
                {
                    _ledger.Update(entry.SessionId, "Recorded", RecordingExecutionLedger.AppendDiagnostic(entry.Reason,
                        "已从原会话的保存记录核对 MP4。"), saved);
                    _worker?.ConfirmRecoveredOutput(entry, saved);
                    if (_last is { Phase: "Unconfirmed", Control: { Owner: "Automatic" } control } &&
                        control.SessionId == entry.SessionId && control.OccurrenceId == entry.Key)
                        _last = _last with { Phase = saved.Phase, Message = saved.Message, Bytes = saved.Bytes,
                            OutputFile = saved.OutputFile, RecoveryDirectory = saved.RecoveryDirectory, Error = null };
                    withParts.Remove(entry.SessionId);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // A later probe can retry persisting the same receipt.
                }
            }
            Volatile.Write(ref _withRecoverableParts, withParts);
        }
        finally { _gate.Release(); }
    }
}
