using System.Diagnostics;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

public sealed partial class RecordingService
{
    private static readonly int[] RestartProbeDelaysSeconds = [0, 2, 6, 12, 30, 60, 80];
    private readonly Task _restartReconciliation;
    private HashSet<Guid> _interruptedWithParts = [];

    private RecordingExecution[] RecentExecutions()
    {
        var withParts = Volatile.Read(ref _interruptedWithParts);
        return _ledger.Document.Entries.TakeLast(20).Reverse().Select(entry =>
        {
            if (entry.Phase != "Interrupted") return entry;
            if (withParts.Contains(entry.SessionId))
                return entry with
                {
                    OutputFile = null,
                    RecoveryDirectory = _ledger.RecoveryHint(entry),
                    Reason = RecordingExecutionLedger.AppendDiagnostic(entry.Reason, "原会话目录发现保留片段，可打开检查。")
                };
            return entry with { OutputFile = null, RecoveryDirectory = null };
        }).ToArray();
    }

    private async Task ReconcileRestartedRecordingsAsync(CancellationToken token)
    {
        var pending = _ledger.Document.Entries.TakeLast(20).Where(entry => entry.Phase == "Interrupted")
            .Select(entry => entry with { RecoveryDirectory = _ledger.RecoveryHint(entry) })
            .Where(entry => entry.RecoveryDirectory is not null).ToArray();
        if (pending.Length == 0) return;

        try
        {
            // The old recorder may still be finalizing after losing Host. Probe the known
            // locations in the background, up to its independent shutdown deadline.
            foreach (int delay in RestartProbeDelaysSeconds)
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                var probe = Stopwatch.StartNew();
                var budget = TimeSpan.FromSeconds(5);
                var evidence = await Task.Run(() => pending
                    .TakeWhile(_ => !token.IsCancellationRequested && probe.Elapsed < budget)
                    .Select(entry =>
                    (Entry: entry, Finding: RecordingSessionEvidence.Inspect(entry))).ToArray(), token)
                    .WaitAsync(budget, token).ConfigureAwait(false);
                Volatile.Write(ref _interruptedWithParts, evidence.Where(item => item.Finding.HasParts)
                    .Select(item => item.Entry.SessionId).ToHashSet());
                var saved = evidence.Where(item => item.Finding.VerifiedOutput is not null).ToArray();
                if (saved.Length == 0) continue;

                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    foreach (var (entry, finding) in saved)
                    {
                        try
                        {
                            _ledger.Update(entry.SessionId, "Recorded", RecordingExecutionLedger.AppendDiagnostic(
                                entry.Reason, "重启后找回录制器已校验的 MP4。"),
                                new("Saved", "录制器已保存并校验成品", OutputFile: finding.VerifiedOutput));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                        {
                            // Keep the interrupted row and try writing the receipt on a later pass.
                        }
                    }
                    var recorded = _ledger.Document.Entries.Where(entry => entry.Phase == "Recorded")
                        .Select(entry => entry.SessionId).ToHashSet();
                    pending = pending.Where(entry => !recorded.Contains(entry.SessionId)).ToArray();
                    if (pending.Length == 0) return;
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException) { /* Do not queue more file access behind an unavailable output drive. */ }
    }
}
