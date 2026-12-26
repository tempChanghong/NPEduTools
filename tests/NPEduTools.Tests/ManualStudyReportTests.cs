using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed partial class ManualStudyTests
{
    private static async Task<StudyReportState> FinishManualStudy(Fixture f)
    {
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        f.Time.Ms += 23000;
        f.Captures.Last().Sample();
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome);
        await f.Ended();
        return f.Manual.Report();
    }

    [Theory]
    [InlineData(6000, true)]
    [InlineData(306000, false)]
    public async Task Booking_preparing_and_cancellation_keep_the_report_but_never_reopen_it(int delay, bool visible)
    {
        await using var f = new Fixture();
        var first = await FinishManualStudy(f);
        Assert.NotNull(first.Data);
        Assert.False(first.Available);
        f.Time.Ms += delay;
        Assert.Equal(visible, f.Manual.Report().Available);
        Assert.Equal("Succeeded", f.Start(f.Time.GetUtcNow().AddMinutes(20)).Outcome);
        CheckPrevious("Waiting");
        f.Time.Ms += 18 * 60000;
        f.Manual.Tick();
        CheckPrevious("Preparing");
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome);
        CheckPrevious("Cancelled");
        Assert.Single(Directory.GetFiles(f.Folder, "*.json"));
        await using var restart = new ManualStudyService(f.Noise, () => f.School, () => false, f.Folder, f.Time, false);
        Assert.Null(restart.Report().Data);

        void CheckPrevious(string phase)
        {
            Assert.Equal(phase, f.Manual.Status().State);
            var report = f.Manual.Report();
            Assert.Equal(first.Version, report.Version);
            Assert.Same(first.Data, report.Data);
            Assert.False(report.Available);
            Assert.Equal(0, report.RemainingSeconds);
            var marker = f.Manual.Handle(new(1, Guid.NewGuid(), "manual.study.status")).StudyReport!;
            Assert.Equal(first.Version, marker.Version);
            Assert.Null(marker.Data);
            Assert.False(marker.Available);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Next_report_replaces_the_old_one_only_after_capture_ends_even_without_samples(bool takeover)
    {
        await using var f = new Fixture();
        var first = await FinishManualStudy(f);
        f.Time.Ms += 6000;
        Assert.Equal("Succeeded", f.Start().Outcome);
        for (int i = 0; i < 100 && f.Noise.Snapshot().State != "Active"; i++) await Task.Delay(10);
        f.Manual.Tick();
        Assert.Equal("Active", f.Manual.Status().State);
        Assert.Same(first.Data, f.Manual.Report().Data);
        Assert.False(f.Manual.Report().Available);
        f.Time.Ms += 2000;
        if (takeover) f.Noise.SetScheduledPriority(true);
        else Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome);
        await f.Ended();
        f.Time.Ms += 5000;
        var next = f.Manual.Report();
        Assert.NotEqual(first.Version, next.Version);
        Assert.NotEqual(first.Data!.Window, next.Data!.Window);
        Assert.Equal(0, next.Data.SampledSeconds);
        Assert.Equal(!takeover, next.Available);
    }

    [Theory]
    [InlineData("schoolId")]
    [InlineData("termId")]
    [InlineData("classId")]
    public async Task Changed_school_context_retires_reports_even_when_the_original_class_returns(string field)
    {
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/study-device-cases.json")))![0]!["value"]!.DeepClone().AsObject();
        await using var study = new StudySettingsService(() => SchoolClockFrame.Unavailable("synthetic"), () => false, background: false);
        study.BindStudy(config["identity"]!.ToJsonString());
        study.ApplyStudy(config);
        await using var f = new Fixture(reportScope: () => study.ManualReportScope);
        var first = await FinishManualStudy(f);
        f.Time.Ms += 6000;
        config["version"] = new string('b', 64);
        study.ApplyStudy(config);
        Assert.Same(first.Data, f.Manual.Report().Data);
        Assert.True(f.Manual.Report().Available);
        var other = config.DeepClone().AsObject();
        other["scope"]![field] = "other";
        study.ApplyStudy(other);
        study.ApplyStudy(config);
        Assert.Null(f.Manual.Report().Data);
        Assert.Null(f.Manual.Report().Version);
        Assert.False(f.Manual.Report().Available);
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        study.ApplyStudy(other);
        f.Time.Ms += 6000;
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome);
        await f.Ended();
        Assert.Null(f.Manual.Report().Data);
        Assert.NotNull((await FinishManualStudy(f)).Data);
        study.BindStudy(null);
        Assert.Null(f.Manual.Report().Data);
    }
}
