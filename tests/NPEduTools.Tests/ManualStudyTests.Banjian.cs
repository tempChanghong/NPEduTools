using NPEduTools.Contracts;

namespace NPEduTools.Tests;

public sealed partial class ManualStudyTests
{
    [Fact]
    public async Task Offline_manual_banjian_read_only_grant_preserves_capture_and_stops_at_takeover()
    {
        await using var f = new Fixture();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var shown = f.Manual.Display.Snapshot();
        var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "manual.study.banjian",
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, shown.Manual!.SessionId, null),
            StudyBanjianLeased: true);
        Assert.Null(Protocol.Validate(request));
        var before = f.Noise.StudyReportSnapshot()!.Raw.SampledSeconds;
        var grant = f.Manual.Handle(request);
        Assert.Equal("Succeeded", grant.Outcome);
        Assert.Equal(shown.Execution!.SessionId, grant.Study!.Execution!.SessionId);
        Assert.Equal("Rejected", f.Manual.Handle(request with
        {
            StudyBanjian = request.StudyBanjian! with { ManualSessionId = Guid.NewGuid() }
        }).Outcome);
        Assert.Equal("Rejected", f.Manual.Handle(request with
        {
            StudyBanjian = request.StudyBanjian! with { SnapshotId = new string('a', 64) }
        }).Outcome);

        for (int i = 0; i < 5; i++)
        {
            f.Time.Ms += 100;
            f.Captures[0].Sample();
        }
        Assert.True(f.Noise.StudyReportSnapshot()!.Raw.SampledSeconds > before);
        Assert.Single(f.Captures);
        Assert.False(f.Captures[0].Disposed);

        f.Blocked = true;
        Assert.Equal("Rejected", f.Manual.Handle(request).Outcome);
        Assert.Equal("Active", f.Manual.Status().State); // The request itself cannot stop capture.
        f.Manual.Tick();
        await f.Ended();
        f.Blocked = false;
        Assert.Equal("Rejected", f.Manual.Handle(request).Outcome);
    }

    [Fact]
    public async Task Manual_banjian_edit_requires_the_live_session_and_no_snapshot()
    {
        await using var f = new Fixture();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var shown = f.Manual.Display.Snapshot();
        var edit = new HostRequest(Protocol.Version, Guid.NewGuid(), "manual.study.banjian.edit",
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, shown.Manual!.SessionId, null),
            StudyBanjianLeased: true);
        Assert.Null(Protocol.Validate(edit));
        Assert.Equal("open-study-banjian", Protocol.NoisePurpose(edit));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with
            { StudyBanjian = edit.StudyBanjian! with { SnapshotId = new string('a', 64) } }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with
            { StudyBanjian = edit.StudyBanjian! with { ManualSessionId = null } }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with
            { StudyBanjian = edit.StudyBanjian! with { ManualSessionId = Guid.Empty } }));
        Assert.Equal("UnexpectedParameters", Protocol.Validate(edit with { ObserveMs = 100 }));
        Assert.Equal("InvalidStudyBanjianOpen", Protocol.Validate(edit with { Capability = "study.banjian.edit" }));

        var grant = f.Manual.Handle(edit);
        Assert.Equal("Succeeded", grant.Outcome);
        Assert.Equal("允许在自习中使用班笺编辑作业。", grant.Message);
    }

    [Fact]
    public async Task Manual_banjian_permit_cannot_return_after_a_brief_takeover_denial()
    {
        await using var f = new Fixture();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var current = f.Manual.Display.Snapshot();
        var open = new HostRequest(Protocol.Version, Guid.NewGuid(), "manual.study.banjian",
            StudyBanjian: new(current.Display!.InstanceId, current.Version!, current.Window!, current.Manual!.SessionId, null),
            StudyBanjianLeased: true);
        var permit = Assert.IsType<Guid>(f.Manual.Handle(open).StudyBanjianPermit);
        HostResponse Renew() => f.Manual.Handle(open with { RequestId = Guid.NewGuid(), StudyBanjianPermit = permit });
        Assert.Equal(permit, Renew().StudyBanjianPermit);

        // The display request observes a brief takeover before the next capture tick.
        f.Blocked = true;
        Assert.Equal("STUDY_BANJIAN_UNAVAILABLE", Renew().ErrorCode);
        f.Blocked = false;

        // A lost rejection leaves the App sending its old permit on the next request.
        Assert.Equal("CLASSROOM_POLICY_CHANGED", Renew().ErrorCode);
        var fresh = Assert.IsType<Guid>(f.Manual.Handle(open with { RequestId = Guid.NewGuid() }).StudyBanjianPermit);
        Assert.NotEqual(permit, fresh);
        Assert.Equal("Active", f.Manual.Status().State);
        Assert.False(Assert.Single(f.Captures).Disposed);
    }

    [Fact]
    public async Task Study_Banjian_password_grant_is_scoped_and_revokes_without_touching_manual_capture()
    {
        await using var f = new Fixture(managed: true);
        Assert.Null(f.Noise.BindSchoolManagement(Scope));
        Assert.Null(f.Noise.ApplySchoolManagement(Scope, SchoolManagementTests.Credential()));
        f.Noise.SetClassroomActionPolicy(Version, "allow", "allow", null, Scope, openStudyBanjian: "password");
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var shown = f.Manual.Display.Snapshot();
        var target = new HostRequest(1, Guid.NewGuid(), "manual.study.banjian",
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, shown.Manual!.SessionId, null),
            StudyBanjianLeased: true);
        Assert.Equal("MANAGEMENT_REQUIRED", f.Manual.Handle(target).ErrorCode);

        var prior = f.Noise.ManagementHandle(new(1, Guid.NewGuid(), "noise.management.status.classroom-policy.v5"));
        Assert.Null(prior.NoiseProtection!.ClassroomPolicy!.OpenStudyBanjian);
        var modern = f.Noise.ManagementHandle(new(1, Guid.NewGuid(), "noise.management.status.classroom-policy.v7"));
        var status = modern.NoiseProtection!;
        Assert.Equal("password", status.ClassroomPolicy!.OpenStudyBanjian);

        HostResponse Authorize(string secret, StudyBanjianOpen? board) => f.Noise.ManagementHandle(new(1, Guid.NewGuid(),
            "noise.management.command", NoiseManagement: new("authorize", secret, Purpose: Protocol.NoisePurpose(target),
                InstanceId: status.InstanceId, SessionId: status.SessionId, TargetRequestId: target.RequestId,
                ClassroomPolicyVersion: status.ClassroomPolicy.Version, StudyBanjianTarget: board)));
        Assert.Equal("InvalidNoiseManagementCommand", Authorize("school-password", null).ErrorCode);
        Assert.Equal("MANAGEMENT_SECRET_INVALID", Authorize("wrong-password", target.StudyBanjian).ErrorCode);
        var wrongTicket = Assert.IsType<Guid>(Authorize("school-password",
            target.StudyBanjian! with { ManualSessionId = Guid.NewGuid() }).NoiseProtection?.Ticket);
        Assert.Equal("MANAGEMENT_REQUIRED", f.Manual.Handle(target with { NoiseAuthorization = wrongTicket }).ErrorCode);

        var ticket = Assert.IsType<Guid>(Authorize("school-password", target.StudyBanjian).NoiseProtection?.Ticket);
        var accepted = target with { NoiseAuthorization = ticket };
        var permit = Assert.IsType<Guid>(f.Manual.Handle(accepted).StudyBanjianPermit);
        Assert.Equal("MANAGEMENT_REQUIRED", f.Manual.Handle(accepted).ErrorCode);
        var renewal = target with { RequestId = Guid.NewGuid(), StudyBanjianPermit = permit };
        Assert.Equal(permit, f.Manual.Handle(renewal).StudyBanjianPermit);

        f.Noise.SetClassroomActionPolicy(NextVersion, "deny", "deny", null, Scope, openStudyBanjian: "password");
        Assert.Equal(permit, f.Manual.Handle(renewal).StudyBanjianPermit);
        Assert.Null(f.Noise.ApplySchoolManagement(Scope, SchoolManagementTests.Credential(2)));
        Assert.Equal("CLASSROOM_POLICY_CHANGED", f.Manual.Handle(renewal).ErrorCode);
        var before = f.Noise.StudyReportSnapshot()!.Raw.SampledSeconds;
        for (int i = 0; i < 5; i++)
        {
            f.Time.Ms += 100;
            f.Captures[0].Sample();
        }
        Assert.True(f.Noise.StudyReportSnapshot()!.Raw.SampledSeconds > before);
        Assert.Equal("Active", f.Manual.Status().State);
        Assert.False(f.Captures[0].Disposed);
    }
}
