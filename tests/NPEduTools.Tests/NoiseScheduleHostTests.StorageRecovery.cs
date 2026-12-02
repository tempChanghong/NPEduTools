using System.Text.Json.Nodes;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Tests;

public sealed partial class NoiseScheduleHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recover_automatic_start_in_same_host_after_journal_write_lock_released(bool study)
    {
        await using var f = new Fixture();
        var config = study ? StudyConfig(f) : null;
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        byte[] durable = File.ReadAllBytes(path);

        using (var blocker = new FileStream(path + ".tmp", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            if (config is not null) Select(f, config);
            for (int i = 0; i < 12; i++) f.Tick();
            Assert.Equal("SCHEDULE_STORE_RETRY_PENDING", f.Scheduler.Observe().Text("reason"));
            Assert.Empty(f.Captures);
            Assert.Equal(durable, File.ReadAllBytes(path));
        }

        if (config is null) f.Scheduler.Confirm(f.Policy());
        else f.Scheduler.ConfirmStudyExecution(config, Grant(config));
        await f.Start();
        for (int i = 0; i < 12; i++) f.Tick();
        Assert.Single(f.Captures);
        var session = f.Noise.Snapshot().SessionId;
        var reread = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(session, reread["ownedId"]!.GetValue<Guid>());
        Assert.Equal(f.Scope, reread["scope"]!.GetValue<string>());
    }

    [Fact]
    public async Task Startup_journal_read_lock_recovers_in_the_same_host()
    {
        await using var f = new Fixture();
        await f.Scheduler.DisposeAsync();
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            f.Scheduler = f.NewScheduler();
            f.Scheduler.Bind(f.Scope, true);
            f.Scheduler.Confirm(f.Policy());
            for (int i = 0; i < 8; i++) f.Tick();
            Assert.Equal("SCHEDULE_STORE_RETRY_PENDING", f.Scheduler.Observe().Text("reason"));
            Assert.Empty(f.Captures);
        }

        await f.Start();
        Assert.Single(f.Captures);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Journal_recovery_never_resumes_a_revoked_or_ended_study(bool study, bool ended)
    {
        await using var f = new Fixture();
        var config = study ? StudyConfig(f) : null;
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        using (var blocker = new FileStream(path + ".tmp", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            if (config is null)
            {
                var policy = f.Policy();
                policy["policy"]!["rules"]![0]!["end"] = "19:01";
                f.Scheduler.Confirm(policy);
            }
            else
            {
                config["effective"]!["settings"]!["schedule"]!["rules"]![0]!["end"] = "19:01";
                Select(f, config);
            }
            for (int i = 0; i < 8; i++) f.Tick();
            Assert.Equal("SCHEDULE_STORE_RETRY_PENDING", f.Scheduler.Observe().Text("reason"));
            if (ended) while (f.Time.Ms < 62000) f.Tick();
            else f.Scheduler.Bind(f.Scope, false);
        }

        for (int i = 0; i < 8; i++) f.Tick();
        Assert.Equal(ended ? "OUTSIDE_WINDOW" : "NOT_ELIGIBLE", f.Scheduler.Observe().Text("reason"));
        Assert.Empty(f.Captures);
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["ownedId"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_never_recreates_a_missing_commit_or_replaces_corruption(bool missing)
    {
        await using var f = new Fixture();
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        using (var blocker = new FileStream(path + ".tmp", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            for (int i = 0; i < 8; i++) f.Tick();
            Assert.Equal("SCHEDULE_STORE_RETRY_PENDING", f.Scheduler.Observe().Text("reason"));
            if (missing) File.Delete(path);
            else File.WriteAllText(path, "{corrupted while waiting");
        }

        for (int i = 0; i < 8; i++) f.Tick();
        Assert.Equal("SCHEDULE_STORE_DAMAGED", f.Scheduler.Observe().Text("reason"));
        Assert.Empty(f.Captures);
        if (missing) Assert.False(File.Exists(path));
        else Assert.Equal("{corrupted while waiting", File.ReadAllText(path));
    }

    [Fact]
    public async Task Failed_stop_is_never_replayed_or_forgotten_to_restart_capture()
    {
        await using var f = new Fixture();
        await f.Start();
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        byte[] durable = File.ReadAllBytes(path);
        using (var blocker = new FileStream(path + ".tmp", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var reply = f.Noise.Handle(f.Command("stop"));
            Assert.Equal("SCHEDULE_STORE_UNAVAILABLE", reply.ErrorCode);
            Assert.Equal(durable, File.ReadAllBytes(path));
        }

        f.Tick();
        await Until(() => !f.Noise.CaptureBusy);
        for (int i = 0; i < 8; i++) f.Tick();
        Assert.Equal("SCHEDULE_STORE_UNAVAILABLE", f.Scheduler.Observe().Text("reason"));
        Assert.Single(f.Captures);
        Assert.Equal(durable, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Recovery_preserves_a_durable_skip_after_a_failed_school_resume()
    {
        await using var f = new Fixture();
        var config = StudyConfig(f);
        Select(f, config);
        await f.Start();
        await StopStudy(f);
        string path = Path.Combine(f.Path, "noise-schedule-state.json");
        var command = StudyResume(f, config);

        using (var blocker = new FileStream(path + ".tmp", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            f.Scheduler.ApplyStudyResume(config, command);
            Assert.Equal("REJECTED", f.Scheduler.ObserveStudyResumeReceipt()!.Text("outcome"));
        }

        for (int i = 0; i < 8; i++) f.Tick();
        Assert.Equal("WINDOW_SKIPPED", f.Scheduler.Observe().Text("reason"));
        Assert.Equal("REJECTED", f.Scheduler.ObserveStudyResumeReceipt()!.Text("outcome"));
        Assert.Single(f.Captures);
        Assert.Contains("Skipped", File.ReadAllText(path));
    }
}
