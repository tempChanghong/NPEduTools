using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed class StudyDisplayContinuationTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.MinValue;
    }
    private static StudyHostState State()
    {
        var start = new DateTimeOffset(2026, 10, 19, 19, 15, 0, TimeSpan.Zero);
        return new("version", "APPLIED", "", "ACTIVE", "Active", "", true, start.AddMinutes(10),
            new(start, start.AddMinutes(135)), null, null, Display: new(Guid.NewGuid(), true, true, 0));
    }
    [Fact]
    public void Failure_does_not_renew_the_confirmed_end_or_advance_school_time()
    {
        var clock = new Clock(); var continuation = new StudyDisplayContinuation(clock); var state = State();
        Assert.False(continuation.CanKeep); continuation.Observe(state, TimeSpan.FromMilliseconds(100));
        long remaining = (long)(state.Window!.End - state.SchoolNow!.Value).TotalMilliseconds + 5000 - 100;
        for (clock.Ms = 0; clock.Ms < remaining; clock.Ms += 500) Assert.True(continuation.CanKeep);
        clock.Ms = remaining - 1; Assert.True(continuation.CanKeep);
        clock.Ms++; Assert.False(continuation.CanKeep);
        Assert.Equal(state.Window.Start.AddMinutes(10), state.SchoolNow);
        clock.Ms += 60_000; Assert.False(continuation.CanKeep);
    }

    [Theory]
    [InlineData("STUDY_OFFLINE", 60, 59800)]
    [InlineData("CONFIGURATION_STALE", 2400, 2399800)]
    [InlineData("TEMPORARILY_UNAVAILABLE", 300, 299800)]
    [InlineData("RATE_LIMITED", 15, 14800)]
    [InlineData("SCHOOL_CLOCK_UNAVAILABLE", 2, 1800)]
    public void Sync_wait_is_bounded_by_last_confirmation_and_class_end(string reason, int secondsLeft, int limitMs)
    {
        var clock = new Clock();
        var continuation = new StudyDisplayContinuation(clock);
        var state = State();
        state = state with { SchoolNow = state.Window!.End.AddSeconds(-secondsLeft) };
        bool clockLost = reason == "SCHOOL_CLOCK_UNAVAILABLE";
        var waiting = state with { Phase = "Blocked", ClockReady = false, Window = null,
            PolicyState = clockLost ? "APPLIED" : "UNAVAILABLE", Version = clockLost ? state.Version : null,
            Reason = reason, Display = state.Display! with { Available = false } };
        Assert.False(continuation.TryWaitForSchoolSync(waiting));
        continuation.Observe(state, TimeSpan.FromMilliseconds(200));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { Reason = "BINDING_CHANGED" }));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { ProjectionPriority = true }));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { Mode = "Exam" }));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { Display = waiting.Display! with { InstanceId = Guid.NewGuid() } }));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { Display = waiting.Display! with { Selected = false } }));
        Assert.False(continuation.TryWaitForSchoolSync(waiting with { Display = waiting.Display! with { HiddenRemainingSeconds = 60 } }));
        foreach (int elapsed in new[] { 0, 8000, 15000, 300000, limitMs - 1 }.Where(ms => ms < limitMs))
        {
            clock.Ms = elapsed;
            Assert.True(continuation.TryWaitForSchoolSync(waiting));
        }
        clock.Ms = limitMs;
        Assert.False(continuation.TryWaitForHost());
        Assert.False(continuation.CanKeep);
        Assert.False(continuation.TryWaitForSchoolSync(waiting));
        continuation.Observe(state);
        Assert.True(continuation.CanKeep);
    }
    [Fact]
    public void Scheduled_preparation_cannot_start_offline_even_if_the_host_pipe_also_fails()
    {
        var clock = new Clock();
        var continuation = new StudyDisplayContinuation(clock);
        var state = State();
        state = state with { Phase = "Preparing", SchoolNow = state.Window!.Start.AddMinutes(-5) };
        var waiting = state with { Phase = "Blocked", PolicyState = "UNAVAILABLE", Reason = "STUDY_OFFLINE",
            SchoolNow = null, Window = null, Version = null, ClockReady = false, Display = state.Display! with { Available = false } };
        continuation.Observe(state, TimeSpan.FromMilliseconds(300));
        Assert.True(continuation.TryWaitForSchoolSync(waiting));
        clock.Ms = 1199;
        Assert.False(continuation.SchoolStatusStale);
        clock.Ms = 1200;
        Assert.True(continuation.SchoolStatusStale);
        clock.Ms = 299699;
        Assert.True(continuation.TryWaitForHost());
        clock.Ms++;
        Assert.False(continuation.TryWaitForSchoolSync(waiting));
        Assert.False(continuation.CanKeep);
    }
    [Theory]
    [InlineData("withdrawn")][InlineData("unselected")][InlineData("clock")][InlineData("policy")]
    [InlineData("phase")][InlineData("projection")][InlineData("expired")][InlineData("early")]
    [InlineData("stale")][InlineData("negative-age")][InlineData("no-window")][InlineData("invalid-window")]
    public void New_authoritative_denial_invalidates_old_permission(string reason)
    {
        var clock = new Clock(); var continuation = new StudyDisplayContinuation(clock); var state = State();
        continuation.Observe(state); Assert.True(continuation.CanKeep);
        var denied = reason switch
        {
            "withdrawn" => state with { Display = state.Display! with { Available = false } },
            "unselected" => state with { Display = state.Display! with { Selected = false } },
            "clock" => state with { ClockReady = false },
            "policy" => state with { PolicyState = "DISABLED" },
            "phase" => state with { Phase = "Outside" },
            "projection" => state with { ProjectionPriority = true },
            "expired" => state with { SchoolNow = state.Window!.End.AddSeconds(5) },
            "early" => state with { SchoolNow = state.Window!.Start.AddSeconds(-301) },
            "no-window" => state with { Window = null },
            "invalid-window" => state with { Window = new(state.Window!.End, state.Window.Start) },
            _ => state
        };
        continuation.Observe(denied, reason == "stale" ? TimeSpan.FromSeconds(1.5) : reason == "negative-age" ? TimeSpan.FromTicks(-1) : default);
        Assert.False(continuation.CanKeep);
    }
    [Fact]
    public void Manual_preparation_uses_configured_lead_but_never_continues_past_start_without_confirmation()
    {
        var clock = new Clock(); var continuation = new StudyDisplayContinuation(clock); var state = State();
        state = state with { Phase = "Preparing", SchoolNow = state.Window!.Start.AddMinutes(-10),
            Manual = new(Guid.NewGuid(), 1, Guid.NewGuid(), "Preparing", null, null, null, true, 600, 900) };
        continuation.Observe(state); Assert.True(continuation.CanKeep);
        clock.Ms = 605000; Assert.False(continuation.CanKeep);
        continuation.Observe(state with { Manual = state.Manual with { DisplayLeadSeconds = 120 } });
        Assert.False(continuation.CanKeep);
    }
    [Fact]
    public void Fresh_shorter_window_replaces_deadline_and_preparation_and_end_are_bounded()
    {
        var clock = new Clock(); var continuation = new StudyDisplayContinuation(clock); var state = State();
        continuation.Observe(state); clock.Ms = 1000;
        state = state with { Window = new(state.Window!.Start, state.SchoolNow!.Value.AddSeconds(10)) };
        continuation.Observe(state); clock.Ms += 14999; Assert.True(continuation.CanKeep);
        clock.Ms++; Assert.False(continuation.CanKeep);
        continuation.Observe(state with { Phase = "Preparing", SchoolNow = state.Window.Start.AddMinutes(-5) }); Assert.True(continuation.CanKeep);
        clock.Ms += 300000; Assert.True(continuation.CanKeep); // Bridge an ordinary phase-change poll without flicker.
        clock.Ms += 5000; Assert.False(continuation.CanKeep);
        continuation.Observe(state with { Phase = "Ended", SchoolNow = state.Window.End.AddSeconds(4) }); Assert.True(continuation.CanKeep);
        clock.Ms += 1000; Assert.False(continuation.CanKeep);
    }
}
