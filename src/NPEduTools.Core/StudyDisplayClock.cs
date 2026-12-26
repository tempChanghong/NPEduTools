using NPEduTools.Contracts;

namespace NPEduTools.Core;

/// <summary>Presentation only. Never feed this estimate back into a schedule, capture, cue or permission.</summary>
public sealed class StudyDisplayClock(TimeProvider time)
{
    private const double LifetimeMs = 1500;
    private readonly record struct Source(Guid? Display, string? Version, SchoolNoiseWindow? Window,
        Guid? Manual, string Mode, string Clock, Guid? Connection, Guid? Bridge, long? Epoch);
    private Source? _source;
    private long _at, _sequence;
    private DateTimeOffset _sample, _anchor;
    private double _budgetMs, _rate;
    private bool _legacy;

    public void Reset() => _source = null;

    public void Apply(StudyHostState state, TimeSpan transportAge)
    {
        if (state is not { ClockReady: true, PolicyState: "APPLIED", SchoolNow: { } stamp } ||
            stamp.Year is < 2 or > 9998 || transportAge < TimeSpan.Zero)
        {
            Reset();
            return;
        }
        // Manual and exam clocks are sampled directly by the Host, without the ClassIsland cache.
        bool local = state.Manual is not null || state.ClockSource == "Windows";
        var sample = local ? null : state.ClockSample;
        var source = new Source(state.Display?.InstanceId, state.Version, state.Window, state.Manual?.SessionId,
            state.Mode, state.ClockSource, sample?.ConnectionId, sample?.BridgeInstanceId, sample?.Epoch);
        bool same = _source == source;
        // A single response may be applied before and after auxiliary reads. A frozen stamp with
        // a new sequence is also not evidence that time has advanced.
        if (same && sample is not null && sample.Sequence <= _sequence) return;
        if (same && stamp == _sample)
        {
            _sequence = sample?.Sequence ?? 0;
            return;
        }

        var at = time.GetTimestamp();
        double age = sample?.AgeMs ?? 0;
        double rtt = transportAge.TotalMilliseconds;
        double budget = LifetimeMs - age - rtt;
        if (!double.IsFinite(age) || age < 0 || budget <= 0 || sample is { Sequence: < 0 } or { Epoch: < 0 })
        {
            // A late response cannot renew or erase a still-valid anchor from the same source.
            if (!same) Reset();
            return;
        }
        // Use the full request duration to bound freshness, but only the estimated return trip
        // for phase. Legacy school packets do not describe the cache age, so display them verbatim.
        bool legacy = !local && sample is null;
        var target = legacy ? stamp : stamp.AddMilliseconds(age + rtt / 2);
        double elapsed = same ? time.GetElapsedTime(_at, at).TotalMilliseconds : 0;
        double rate = 1;
        if (same && !legacy && elapsed >= 0 && elapsed < _budgetMs)
        {
            var current = _anchor.AddMilliseconds(elapsed * _rate);
            // An unusually slow IPC trip is useful for liveness but unreliable for fine correction.
            double error = (target - current).TotalMilliseconds;
            if (rtt > 400 && Math.Abs(error) < 1000) error = 0;
            if (Math.Abs(error) < 1000)
            {
                target = current;
                if (Math.Abs(error) >= 40)
                    rate += Math.Clamp(error / (Math.Abs(error) <= 200 ? 5000 : 2500), -.08, .08);
            }
        }
        _source = source;
        _sequence = sample?.Sequence ?? 0;
        _sample = stamp;
        _at = at;
        _anchor = target;
        _rate = rate;
        _budgetMs = budget;
        _legacy = legacy;
    }

    public readonly record struct Reading(DateTimeOffset? Now, TimeSpan? NextTick);

    public Reading Read()
    {
        if (_source is null) return default;
        double elapsed = time.GetElapsedTime(_at).TotalMilliseconds;
        if (elapsed < 0 || elapsed >= _budgetMs) return default;
        if (_legacy) return new(_sample, null);
        var now = _anchor.AddMilliseconds(elapsed * _rate);
        // Recompute from the anchor even after a late dispatcher tick. Never count callbacks.
        double untilSecond = (TimeSpan.TicksPerSecond - now.Ticks % TimeSpan.TicksPerSecond) /
            (TimeSpan.TicksPerMillisecond * _rate);
        return new(now, TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(Math.Min(untilSecond, _budgetMs - elapsed)))));
    }
}
