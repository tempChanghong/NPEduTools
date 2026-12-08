using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed partial class StudyDisplayTests
{
    private static HostRequest OpenBanjian(StudyHostState state, string? snapshotId = null) =>
        new(Protocol.Version, Guid.NewGuid(), state.Manual is null ? "study.banjian" : "manual.study.banjian",
            StudyBanjian: new(state.Display!.InstanceId, state.Version!, state.Window!, state.Manual?.SessionId, snapshotId),
            StudyBanjianLeased: true);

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
        Assert.False(service.Snapshot().Display!.Available);
        Assert.Equal("Rejected", service.Handle(open).Outcome);
        projection = false;
        Assert.Equal("CLASSROOM_POLICY_CHANGED", service.Handle(open with
        {
            RequestId = Guid.NewGuid(), StudyBanjianPermit = grant.StudyBanjianPermit
        }).ErrorCode);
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
        var state = State("Preparing", -30) with { Settings = Settings with { Homework = Settings.Homework with { Enabled = false } } };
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

    [Theory]
    [InlineData("WAITING")]
    [InlineData("UNAVAILABLE")]
    [InlineData("UNSUPPORTED")]
    public void Pending_homework_cannot_open_an_empty_Banjian_board(string homeworkState)
    {
        var state = State();
        var pendingHomework = new StudyHomeworkState(homeworkState, null, 0, "2026-10-12", state.Version);
        state = state with { Homework = pendingHomework };
        var service = new StudyDisplayService(() => ("class-A", true, state));
        var pending = OpenBanjian(service.Snapshot());
        Assert.Equal("STUDY_BANJIAN_HOMEWORK_UNAVAILABLE", service.Handle(pending).ErrorCode);

        string snapshotId = new('c', 64);
        state = state with { Homework = new("READY", snapshotId, 1, "2026-10-12", state.Version) };
        var ready = OpenBanjian(service.Snapshot(), snapshotId);
        Guid permit = Assert.IsType<Guid>(service.Handle(ready).StudyBanjianPermit);
        var renewal = ready with { StudyBanjianPermit = permit };
        Assert.Equal(permit, service.Handle(renewal).StudyBanjianPermit);

        var verified = state.Homework;
        state = state with { Homework = pendingHomework };
        Assert.Null(service.Snapshot().Homework!.SnapshotId);
        state = state with { Homework = verified };
        Assert.Equal("CLASSROOM_POLICY_CHANGED", service.Handle(renewal).ErrorCode);
        Assert.NotNull(service.Handle(ready).StudyBanjianPermit);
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
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { StudyBanjianLeased = false }));
        Assert.Null(Protocol.Validate(scheduled with { NoiseAuthorization = Guid.NewGuid() }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with
        {
            NoiseAuthorization = Guid.NewGuid(), StudyBanjianPermit = Guid.NewGuid()
        }));
        Assert.Equal("UnexpectedParameters", Protocol.Validate(scheduled with { ExecutablePath = "program.exe" }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(scheduled with { Capability = "study.status" }));

        var manual = scheduled with { Capability = "manual.study.banjian" };
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(manual));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(manual with { StudyBanjian = command with { ManualSessionId = Guid.Empty } }));
        Assert.Null(Protocol.Validate(manual with { StudyBanjian = command with { ManualSessionId = Guid.NewGuid() } }));
    }

    [Fact]
    public void Banjian_edit_grant_ignores_pending_homework_and_keeps_its_lease_across_snapshot_changes()
    {
        var clock = new Clock();
        var state = State() with { Homework = new("WAITING", null, 0, "2026-10-12", new string('a', 64)) };
        var service = new StudyDisplayService(() => ("class-A", true, state), clock);
        var shown = service.Snapshot();
        var open = new HostRequest(Protocol.Version, Guid.NewGuid(), "study.banjian.edit",
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, null, null),
            StudyBanjianLeased: true);
        Assert.Null(Protocol.Validate(open));
        var grant = service.Handle(open);
        Assert.Equal("Succeeded", grant.Outcome);
        Assert.Equal("允许在自习中使用班笺编辑作业。", grant.Message);
        var permit = Assert.IsType<Guid>(grant.StudyBanjianPermit);

        // A refreshed READY snapshot must neither replace the edit lease nor require one.
        state = state with { Homework = new("READY", new string('c', 64), 1, "2026-10-12", state.Version) };
        service.Snapshot();
        clock.Ms = 500;
        var renewal = open with { RequestId = Guid.NewGuid(), StudyBanjianPermit = permit };
        Assert.Equal(permit, service.Handle(renewal).StudyBanjianPermit);

        // Homework becoming unavailable also must not clear an edit lease.
        state = state with { Homework = new("UNAVAILABLE", null, 0, "2026-10-12", state.Version) };
        service.Snapshot();
        clock.Ms = 1000;
        Assert.Equal(permit, service.Handle(renewal with { RequestId = Guid.NewGuid() }).StudyBanjianPermit);
        clock.Ms = 7100;
        Assert.Equal("CLASSROOM_POLICY_CHANGED", service.Handle(renewal with { RequestId = Guid.NewGuid() }).ErrorCode);
    }

    [Fact]
    public void Banjian_edit_protocol_requires_no_snapshot_and_the_matching_session()
    {
        var service = new StudyDisplayService(() => ("class-A", true, State()));
        var shown = service.Snapshot();
        var edit = new HostRequest(Protocol.Version, Guid.NewGuid(), "study.banjian.edit",
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, null, null),
            StudyBanjianLeased: true);
        Assert.Null(Protocol.Validate(edit));
        Assert.Null(Protocol.Validate(edit with { NoiseAuthorization = Guid.NewGuid() }));
        Assert.Equal("open-study-banjian", Protocol.NoisePurpose(edit));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with
            { StudyBanjian = edit.StudyBanjian! with { SnapshotId = new string('a', 64) } }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with
            { StudyBanjian = edit.StudyBanjian! with { ManualSessionId = Guid.NewGuid() } }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with { StudyBanjianLeased = false }));
        Assert.Equal("UnexpectedParameters", Protocol.Validate(edit with { ObserveMs = 100 }));

        var manual = edit with { Capability = "manual.study.banjian.edit" };
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(manual));
        Assert.Null(Protocol.Validate(manual with
            { StudyBanjian = edit.StudyBanjian! with { ManualSessionId = Guid.NewGuid() } }));
    }

    [Fact]
    public async Task Banjian_edit_stays_under_open_study_banjian_policy_and_six_second_lease()
    {
        var clock = new Clock();
        var state = State() with { Homework = new("WAITING", null, 0, "2026-10-12", new string('a', 64)) };
        string directory = Path.Combine(Path.GetTempPath(), "study-banjian-edit-" + Guid.NewGuid());
        try
        {
            await using var noise = new NoiseService(_ => throw new InvalidOperationException("No capture required."), () => [], clock,
                management: new NoiseManagementStore(directory, clock));
            Assert.Null(noise.BindSchoolManagement("class-A"));
            Assert.Null(noise.ApplySchoolManagement("class-A", SchoolManagementTests.Credential()));
            var service = new StudyDisplayService(() => ("class-A", true, state), clock) { BanjianAccess = noise };
            var shown = service.Snapshot();
            var open = new HostRequest(Protocol.Version, Guid.NewGuid(), "study.banjian.edit",
                StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, null, null),
                StudyBanjianLeased: true);

            noise.SetClassroomActionPolicy(new('a', 64), "allow", "allow", null, "class-A", openStudyBanjian: "deny");
            Assert.Equal("CLASSROOM_ACTION_DENIED", service.Handle(open).ErrorCode);

            noise.SetClassroomActionPolicy(new('b', 64), "allow", "allow", null, "class-A", openStudyBanjian: "password");
            Assert.Equal("MANAGEMENT_REQUIRED", service.Handle(open).ErrorCode);

            var status = noise.ManagementHandle(new(1, Guid.NewGuid(), "noise.management.status.classroom-policy.v7")).NoiseProtection!;
            var authorize = new NoiseManagementCommand("authorize", "school-password", Purpose: Protocol.NoisePurpose(open),
                InstanceId: status.InstanceId, SessionId: status.SessionId, TargetRequestId: open.RequestId,
                ClassroomPolicyVersion: status.ClassroomPolicy!.Version, StudyBanjianTarget: open.StudyBanjian);
            var ticket = Assert.IsType<Guid>(noise.ManagementHandle(new(1, Guid.NewGuid(),
                "noise.management.command", NoiseManagement: authorize)).NoiseProtection?.Ticket);
            var accepted = open with { NoiseAuthorization = ticket };
            Assert.Null(Protocol.Validate(accepted));
            var grant = service.Handle(accepted);
            Assert.Equal("Succeeded", grant.Outcome);
            var permit = Assert.IsType<Guid>(grant.StudyBanjianPermit);

            clock.Ms = 500;
            var renewal = open with { RequestId = Guid.NewGuid(), StudyBanjianPermit = permit };
            Assert.Equal(permit, service.Handle(renewal).StudyBanjianPermit);
            clock.Ms = 6500;
            Assert.Equal("CLASSROOM_POLICY_CHANGED", service.Handle(renewal with { RequestId = Guid.NewGuid() }).ErrorCode);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Banjian_lease_uses_monotonic_expiry_and_checks_live_scheduled_policy()
    {
        var clock = new Clock();
        var state = State() with { Settings = Settings with { Homework = Settings.Homework with { Enabled = false } } };
        await using var noise = new NoiseService(_ => throw new InvalidOperationException("No capture required."), () => [], clock);
        var service = new StudyDisplayService(() => ("class-A", true, state), clock) { BanjianAccess = noise };
        var open = OpenBanjian(service.Snapshot());
        var firstPermit = Assert.IsType<Guid>(service.Handle(open).StudyBanjianPermit);
        HostResponse Renew(Guid permit) => service.Handle(open with { RequestId = Guid.NewGuid(), StudyBanjianPermit = permit });
        Assert.Equal("CLASSROOM_POLICY_CHANGED", Renew(Guid.NewGuid()).ErrorCode);
        clock.Ms = 5000;
        Assert.Equal(firstPermit, Renew(firstPermit).StudyBanjianPermit);
        clock.Ms = 11000;
        Assert.Equal("CLASSROOM_POLICY_CHANGED", Renew(firstPermit).ErrorCode);

        var secondPermit = Assert.IsType<Guid>(service.Handle(open).StudyBanjianPermit);
        noise.SetClassroomActionPolicy(new('a', 64), "allow", "allow", null, "class-A", openStudyBanjian: "deny");
        Assert.Equal("CLASSROOM_ACTION_DENIED", Renew(secondPermit).ErrorCode);
        Assert.Equal("CLASSROOM_ACTION_DENIED", service.Handle(open).ErrorCode);
        Assert.Same(state.Execution, service.Snapshot().Execution);
    }
}
