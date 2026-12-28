using NPEduTools.Contracts;

namespace NPEduTools.Core;

// A read failure may retain an existing window, never authorize a new one or advance school time.
public sealed class StudyDisplayContinuation(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long? _confirmed;
    private TimeSpan _remaining;
    private TimeSpan _phaseRemaining;
    private string? _schoolVersion, _schoolMode;
    private Guid _instance;
    public bool SchoolStatusStale => _schoolVersion is not null && _confirmed is { } at &&
        _time.GetElapsedTime(at) >= _freshFor;
    private TimeSpan _freshFor;
    public bool CanKeep => _confirmed is { } at && _time.GetElapsedTime(at) is var elapsed &&
        elapsed >= TimeSpan.Zero && elapsed < _remaining;

    public void Observe(StudyHostState state, TimeSpan transportAge = default)
    {
        _confirmed = null;
        _schoolVersion = null;
        if (transportAge < TimeSpan.Zero || transportAge >= TimeSpan.FromSeconds(1.5) ||
            state is not { PolicyState: "APPLIED", ClockReady: true, SchoolNow: { } now, Window: { } window,
                Display: { Selected: true, Available: true }, ProjectionPriority: false, Phase: "Preparing" or "Active" or "Ended" } ||
            string.IsNullOrEmpty(state.Version) || window.End <= window.Start ||
            (window.Start - now).TotalSeconds > (state.Manual is { } manual
                ? Math.Clamp(manual.DisplayLeadSeconds, 0, 1800) : StudyPresentationTiming.ScheduledDisplayLeadSeconds)) return;
        // A preparation observation cannot stand in for confirmation that a session actually started.
        var end = state.Phase == "Preparing" ? window.Start : window.End;
        _remaining = end - now + TimeSpan.FromSeconds(StudyPresentationTiming.StageNoticeSeconds) - transportAge;
        if (_remaining <= TimeSpan.Zero) return;
        _confirmed = _time.GetTimestamp();
        if (state is { Phase: "Preparing" or "Active", Manual: null })
        {
            _schoolVersion = state.Version;
            _schoolMode = state.Mode;
            _instance = state.Display.InstanceId;
            _phaseRemaining = end - now - transportAge;
            _freshFor = TimeSpan.FromSeconds(1.5) - transportAge;
        }
    }

    public static bool TransientSchoolFailure(StudyHostState state) =>
        state is { Phase: "Blocked", ClockReady: false, Window: null, Manual: null, ProjectionPriority: false } &&
        state.PolicyState switch
        {
            "UNAVAILABLE" => state.Version is null && state.Reason is "STUDY_OFFLINE" or "TEMPORARILY_UNAVAILABLE" or "RATE_LIMITED" or "CONFIGURATION_STALE",
            "APPLIED" => state.Reason == "SCHOOL_CLOCK_UNAVAILABLE",
            _ => false
        };

    public bool TryWaitForSchoolSync(StudyHostState state) =>
        TransientSchoolFailure(state) && state.Mode == _schoolMode &&
        (state.PolicyState != "APPLIED" || state.Version == _schoolVersion) &&
        state.Display is { Selected: true, Available: false, HiddenRemainingSeconds: 0 } display &&
        display.InstanceId == _instance && TryWaitForHost();

    public bool TryWaitForHost()
    {
        if (_schoolVersion is null) return false;
        // No transition grace while disconnected. Only a new observation can authorize the next phase.
        _remaining = _phaseRemaining;
        return CanKeep;
    }
}
