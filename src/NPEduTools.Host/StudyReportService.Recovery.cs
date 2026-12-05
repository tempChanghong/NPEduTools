using NPEduTools.Contracts;

namespace NPEduTools.Host;

internal sealed record StudyReportRecoveryKey(string ScopeHash, string Mode, SchoolNoiseWindow Window);
internal sealed record StudyReportCheckpoint(Guid HostId, DateTimeOffset RecordedUtc, StudyReportRecoveryKey Key,
    double Offset, StudySessionReport Report);

public sealed partial class StudyReportService
{
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(20);
    private readonly Guid _hostId = Guid.NewGuid();
    private readonly Dictionary<Guid, (long At, bool Complete)> _checkpointed = [];
    private readonly List<(Guid Id, double Start, double End)> _archivedSpans = [];
    private (Guid Id, StudyReportRecoveryKey Key)? _lastCheckpointOwner;
    private StudyReportRecoveryKey? _recoveryKey;
    private string? _recoveryScopeHash;

    internal StudyReportCheckpointStore? Checkpoints { get; init; }
    internal Func<(string? Scope, bool Selected, StudyHostState State, string? RecoveryScopeHash)>? RecoverySnapshot { get; init; }

    private void ClearRecoveryWindow()
    {
        _recoveryKey = null;
        _checkpointed.Clear();
        _archivedSpans.Clear();
        // Keep the last recorder's binding. A still-running recorder may have
        // adopted a revised window, but its cumulative counters include the old one.
    }

    private void ObserveRecoveryWindow(StudyHostState state, SchoolNoiseWindow window)
    {
        if (Checkpoints is null || _recoveryScopeHash is null ||
            state.Execution is not { Owner: "Schedule", State: "Active", SessionId: { } id, SignalFresh: true, ClockReady: true } execution ||
            !MatchesExecutionWindow(state, window, execution)) return;
        var key = new StudyReportRecoveryKey(_recoveryScopeHash, state.Mode, window);
        if (_lastCheckpointOwner is { } prior && prior.Id == id && prior.Key != key) return;
        _lastCheckpointOwner = (id, key);
        _recoveryKey = key;
    }

    private bool CanTrackSession(StudyHostState state, SchoolNoiseWindow window, StudyCaptureState execution)
    {
        if (Checkpoints is null || _recoveryScopeHash is null) return true;
        if (!MatchesExecutionWindow(state, window, execution)) return false;
        return _lastCheckpointOwner is not { } prior || prior.Id != execution.SessionId ||
            prior.Key == new StudyReportRecoveryKey(_recoveryScopeHash, state.Mode, window);
    }

    private static bool MatchesExecutionWindow(StudyHostState state, SchoolNoiseWindow window, StudyCaptureState execution) =>
        execution.Mode == state.Mode && execution.Window == StudySettingsService.ExecutionWindow(window);

    private void SaveCheckpoint(double offset, StudySessionReport report)
    {
        if (Checkpoints is not { } store || _recoveryKey is not { } key || report.Raw.SampledSeconds <= 0) return;
        if (!_checkpointed.ContainsKey(report.SessionId) &&
            _lastCheckpointOwner != (report.SessionId, key)) return;

        long now = _time.GetTimestamp();
        if (_checkpointed.TryGetValue(report.SessionId, out var last) &&
            (last.Complete || !report.Complete && _time.GetElapsedTime(last.At, now) < CheckpointInterval)) return;
        store.Record(new(_hostId, _time.GetUtcNow(), key, offset, report));
        _checkpointed[report.SessionId] = (now, report.Complete);
    }

    private void RecoverSessions(List<(double Offset, StudySessionReport Report)> sessions, List<string> notes)
    {
        if (_recoveryKey is not { } key || Checkpoints is not { } store || _checkpointed.Count == 0) return;
        if (!store.IsLoaded)
            notes.Add("先前统计暂未读取，当前报告按已确认的采样显示。");
        var occupied = new List<(Guid Id, double Start, double End)>(_archivedSpans);
        occupied.AddRange(sessions.Where(x => x.Report.SessionId != Guid.Empty && x.Report.Raw.SampledSeconds > 0).Select(x =>
            (x.Report.SessionId, x.Offset, x.Offset + x.Report.ElapsedSeconds)));
        var liveIds = sessions.Select(x => x.Report.SessionId).ToHashSet();
        double restored = 0;
        bool overlap = false, incomplete = false;
        foreach (var saved in store.Read(key).Reverse())
        {
            var report = saved.Report;
            if (saved.HostId == _hostId || liveIds.Contains(report.SessionId) || occupied.Any(x => x.Id == report.SessionId)) continue;
            double end = saved.Offset + report.ElapsedSeconds;
            // Checkpoints contain aggregates, so an overlapping slice cannot be
            // split without guessing its samples. Prefer the already accepted data.
            if (occupied.Any(x => saved.Offset < x.End && x.Start < end))
            {
                overlap = true;
                continue;
            }
            occupied.Add((report.SessionId, saved.Offset, end));
            sessions.Add((saved.Offset, report));
            restored += report.Raw.SampledSeconds;
            incomplete |= !report.Complete;
        }
        if (restored > 0)
            notes.Add($"已从本时段先前的后台实例恢复 {restored / 60:0.##} 分钟有效采样。");
        if (incomplete) notes.Add("先前后台的统计恢复至最后已保存的检查点，余下时段按实际覆盖显示。");
        if (overlap) notes.Add("部分先前记录的采集时间重叠，已按已有记录统计。");
    }
}
