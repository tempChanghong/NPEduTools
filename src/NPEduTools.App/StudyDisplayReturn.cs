using NPEduTools.Contracts;

namespace NPEduTools.App;

// Uses the existing status poll; a return action never opens a microphone or starts a session.
internal sealed class StudyDisplayReturn(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private StudyHostState? _state;
    private long _at;
    public void Observe(StudyHostState? state) { _state = state; _at = _time.GetTimestamp(); }
    // Null means the display is ineligible. Zero means a previously valid snapshot has expired.
    public TimeSpan? Remaining
    {
        get
        {
            if (!CanReturn(_state)) return null;
            var age = _time.GetElapsedTime(_at);
            var lifetime = TimeSpan.FromSeconds(3.5);
            return age < TimeSpan.Zero || age >= lifetime ? TimeSpan.Zero : lifetime - age;
        }
    }
    internal static bool CanReturn(StudyHostState? state) =>
        state is { PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false, Version: not null,
            Phase: "Preparing" or "Active", Window: not null,
            Display: { Selected: true, Available: false, HiddenRemainingSeconds: > 0 } };

    public bool Available => Remaining > TimeSpan.Zero;
    public HostRequest? Request(bool manual)
    {
        if (!Available) return null;
        var state = _state!;
        return new(1, Guid.NewGuid(), manual ? "manual.study.show" : "study.show",
            StudyHide: new(state.Display!.InstanceId, state.Version!, state.Window!));
    }
}
