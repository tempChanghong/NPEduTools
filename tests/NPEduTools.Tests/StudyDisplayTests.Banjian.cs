using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed partial class StudyDisplayTests
{
    private static HostRequest OpenBanjian(StudyHostState state, string? snapshotId = null) =>
        new(Protocol.Version, Guid.NewGuid(), state.Manual is null ? "study.banjian" : "manual.study.banjian",
            StudyBanjian: new(state.Display!.InstanceId, state.Version!, state.Window!, state.Manual?.SessionId, snapshotId));

    [Fact]
    public void Scheduled_banjian_grant_matches_the_live_display_and_homework_scope()
    {
        var snapshotId = new string('c', 64);
        var state = State() with { Homework = new("READY", snapshotId, 1, "2026-10-12", new string('a', 64)) };
        string? scope = "class-A";
        bool projection = false;
        var service = new StudyDisplayService(() => (scope, true, state), projection: () => projection);
        var shown = service.Snapshot();
        var open = OpenBanjian(shown, snapshotId);
        Assert.Null(Protocol.Validate(open));
        var grant = service.Handle(open);
        Assert.Equal("Succeeded", grant.Outcome);
        Assert.Same(state.Execution, grant.Study!.Execution);
        Assert.True(service.Snapshot().Display!.Available);
        Assert.Equal("Rejected", service.Handle(OpenBanjian(shown, new string('d', 64))).Outcome);
        Assert.Equal("Rejected", service.Handle(OpenBanjian(shown)).Outcome);

        projection = true;
        Assert.Equal("Rejected", service.Handle(open).Outcome);
        projection = false;
        service.Handle(Hide(shown));
        Assert.Equal("Rejected", service.Handle(open).Outcome);
        scope = "class-B";
        Assert.Equal("Rejected", service.Handle(open).Outcome);
        scope = null;
        Assert.Equal("Rejected", service.Handle(OpenBanjian(service.Snapshot(), snapshotId)).Outcome);
    }

    [Fact]
    public void Scheduled_banjian_allows_an_empty_board_only_during_the_current_active_window()
    {
        var state = State("Preparing", -30);
        var service = new StudyDisplayService(() => ("class-A", true, state));
        var request = OpenBanjian(service.Snapshot());
        Assert.Equal("Rejected", service.Handle(request).Outcome);
        state = state with { Phase = "Active", SchoolNow = Window.Start.AddMinutes(1) };
        Assert.Equal("Succeeded", service.Handle(request).Outcome);
        state = state with { SchoolNow = Window.End };
        Assert.Equal("Rejected", service.Handle(request).Outcome);
        var nextWindow = new SchoolNoiseWindow(Window.Start.AddDays(1), Window.End.AddDays(1));
        state = state with { Window = nextWindow, SchoolNow = nextWindow.Start.AddMinutes(1) };
        Assert.Equal("Rejected", service.Handle(request).Outcome);
    }

    [Fact]
    public void Banjian_protocol_requires_the_correct_session_and_cannot_carry_a_password()
    {
        var service = new StudyDisplayService(() => ("class-A", true, State()));
        var scheduled = OpenBanjian(service.Snapshot());
        var command = scheduled.StudyBanjian!;
        Assert.Null(Protocol.Validate(scheduled));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { StudyBanjian = null }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { StudyBanjian = command with { SnapshotId = "not-a-snapshot" } }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { StudyBanjian = command with { ManualSessionId = Guid.NewGuid() } }));
        Assert.Equal("UnexpectedParameters", Protocol.Validate(scheduled with { NoiseAuthorization = Guid.NewGuid() }));
        Assert.Equal("UnexpectedParameters", Protocol.Validate(scheduled with { ExecutablePath = "program.exe" }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { Capability = "study.status" }));

        var manual = scheduled with { Capability = "manual.study.banjian" };
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(manual));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(manual with { StudyBanjian = command with { ManualSessionId = Guid.Empty } }));
        Assert.Null(Protocol.Validate(manual with { StudyBanjian = command with { ManualSessionId = Guid.NewGuid() } }));
    }
}
