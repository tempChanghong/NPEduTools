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
            StudyBanjian: new(shown.Display!.InstanceId, shown.Version!, shown.Window!, shown.Manual!.SessionId, null));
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
}
