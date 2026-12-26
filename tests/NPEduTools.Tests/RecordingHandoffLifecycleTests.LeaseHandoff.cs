using System.Diagnostics;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed partial class RecordingHandoffLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdatesAreSentOnlyToTheNextAutomaticRecording(bool fullSettings)
    {
        await using var f = await Fixture.Open();
        var plans = f.Plans(new(12, 45));
        Guid client = Guid.NewGuid();
        f.Set("_client", client);
        f.Enable();
        var previous = await f.StartWorker(plans[0], "recorder-ready-delayed");
        var previousWorker = Assert.IsType<RecorderProcess>(f.Worker);
        var start = ReadStartCommand(f);
        long lease = f.Field<long>("_appLease");
        long enabledAt = f.Field<long>("_enabledAt");
        long enableVersion = f.Field<long>("_enableVersion");
        var original = Assert.IsType<RecordingOptions>(start.Options);
        Assert.Equal(1000, original.MaximumMegabytesPerHour);

        var expected = original with { MaximumMegabytesPerHour = 1500 };
        if (fullSettings)
        {
            var folder = Directory.CreateDirectory(Path.Combine(f.DirectoryPath, "next")).FullName;
            expected = expected with { OutputDirectory = folder, Microphone = false, SystemAudio = false, FramesPerSecond = 15 };
        }
        var update = await f.Service.HandleAsync(fullSettings
            ? new(Protocol.Version, Guid.NewGuid(), "recording.automatic",
                Automatic: new(RecordingContract.UpdateNextOptions, client, expected))
            : BudgetRequest(client, 1500));
        Assert.Equal("Succeeded", update.Outcome);
        Assert.True(update.Automatic!.Enabled);
        Assert.Same(previousWorker, f.Worker);
        Assert.Equal(previous.SessionId, previousWorker.State.Control!.SessionId);
        Assert.Equal("Recording", previousWorker.State.Phase);
        Assert.Equal(start, ReadStartCommand(f));
        Assert.Equal(expected, f.Field<RecordingOptions>("_options"));
        Assert.Equal(lease, f.Field<long>("_appLease"));
        Assert.Equal(enabledAt, f.Field<long>("_enabledAt"));
        Assert.Equal(enableVersion, f.Field<long>("_enableVersion"));
        Assert.Single(f.Ledger.Document.Entries);

        var stop = await f.Service.HandleAsync(new(Protocol.Version, Guid.NewGuid(), "recording.command",
            Recording: new("stop", Control: previous, ClientId: client)));
        Assert.Equal("Succeeded", stop.Outcome);
        await WaitForPhase(f, "Saved");
        f.Set("_fixture", "recorder-ready-delayed");
        f.Fresh(Now);
        f.ContinueClock();
        await f.Tick().WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForPhase(f, "Recording");

        var next = Assert.IsType<RecorderCommand>(JsonSerializer.Deserialize<RecorderCommand>(
            File.ReadAllText(Path.Combine(expected.OutputDirectory, "start-command.json")), RecordingContract.Json));
        Assert.Equal(plans[1].Key, next.Control!.OccurrenceId);
        Assert.Equal(expected, next.Options);
        Assert.NotEqual(previous.SessionId, next.Control.SessionId);
        Assert.Equal("Recorded", f.Ledger.Document.Entries.Single(entry => entry.Key == plans[0].Key).Phase);
    }

    [Fact]
    public async Task BudgetUpdateNeedsTheOwnerAndAValidLeaseAndDoesNotRestartRecovery()
    {
        await using var f = await Fixture.Open();
        var original = f.Field<RecordingOptions>("_options");
        Guid client = Guid.NewGuid();
        f.Set("_client", client);
        f.Enable();

        Assert.Equal("Rejected", (await f.Service.HandleAsync(BudgetRequest(Guid.NewGuid(), 1500))).Outcome);
        Assert.Equal("Rejected", (await f.Service.HandleAsync(BudgetRequest(client, 1200))).Outcome);
        f.Set("_appLease", 0L);
        Assert.Equal("Rejected", (await f.Service.HandleAsync(BudgetRequest(client, 1500))).Outcome);
        Assert.Same(original, f.Field<RecordingOptions>("_options"));

        long recoveringUntil = RecorderDeadline.After(TimeSpan.FromSeconds(30));
        long recoveryLeaseSince = Stopwatch.GetTimestamp();
        f.Set("_automaticRecoveryUntil", recoveringUntil);
        f.Set("_recoveryLeaseSince", recoveryLeaseSince);
        f.Set("_appLease", recoveryLeaseSince + Stopwatch.Frequency * 8L);
        Assert.Equal("Rejected", (await f.Service.HandleAsync(BudgetRequest(client, 1500))).Outcome);
        await f.Service.HandleAsync(new(Protocol.Version, Guid.NewGuid(), "recording.automatic", Automatic: new("lease", client)));
        long renewedLease = f.Field<long>("_appLease");

        Assert.Equal("Succeeded", (await f.Service.HandleAsync(BudgetRequest(client, 1500))).Outcome);
        Assert.Equal(original with { MaximumMegabytesPerHour = 1500 }, f.Field<RecordingOptions>("_options"));
        Assert.Equal(recoveringUntil, f.Field<long>("_automaticRecoveryUntil"));
        Assert.Equal(recoveryLeaseSince, f.Field<long>("_recoveryLeaseSince"));
        Assert.Equal(renewedLease, f.Field<long>("_appLease"));
        Assert.Equal("Recovering", f.Service.Automatic.NextState);
        Assert.Empty(f.Ledger.Document.Entries);
    }

    private static HostRequest BudgetRequest(Guid client, int budget) =>
        new(Protocol.Version, Guid.NewGuid(), "recording.automatic",
            Automatic: new(RecordingContract.SetBitrateBudgetAction, client, MaximumMegabytesPerHour: budget));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FourSecondHelloRechecksSchoolTimeOnTheSameUnstartedWorker(bool beforeWindowAfterClockChange)
    {
        await using var f = await Fixture.Open();
        var next = PlanAfterCompletedLesson(f, new(12, 45));
        f.Set("_fixture", "recorder-ready-delayed");
        f.Enable();
        f.Fresh(Now);
        f.ContinueClock();
        long originalDeadline = RecorderDeadline.After(next.End - Now.AddSeconds(1));

        var tick = f.Tick();
        var initial = f.Worker;
        Assert.NotNull(initial);
        Assert.Equal("Starting", initial.State.Phase);
        Assert.False(initial.StartMayHaveBeenSent);
        if (beforeWindowAfterClockChange)
        {
            f.Fresh(Now.AddSeconds(-10));
            f.ContinueClock();
        }
        await tick.WaitAsync(TimeSpan.FromSeconds(10));
        if (beforeWindowAfterClockChange)
        {
            Assert.False(initial.StartMayHaveBeenSent);
            Assert.False(File.Exists(StartCommandPath(f)));
            Assert.Single(f.Ledger.Document.Entries);
            Assert.Null(f.Worker);
            return;
        }
        await WaitForPhase(f, "Recording");

        Assert.Same(initial, f.Worker);
        var command = ReadStartCommand(f);
        Assert.Equal("start", command.Action);
        Assert.NotNull(command.Control);
        Assert.Equal(next.Key, command.Control.OccurrenceId);
        Assert.InRange(command.Control.HardDeadline, originalDeadline - Stopwatch.Frequency, originalDeadline + Stopwatch.Frequency / 4);
        Assert.Equal(command.Control.SessionId, f.Ledger.Document.Entries.Single(entry => entry.Key == next.Key).SessionId);
        await f.Tick();
        Assert.Same(initial, f.Worker);
        Assert.Equal(2, f.Ledger.Document.Entries.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyWorkerLeavesTheCourseUnclaimedUntilReleaseOrEndOfTheWindow(bool windowEnded)
    {
        await using var f = await Fixture.Open();
        var next = PlanAfterCompletedLesson(f, windowEnded ? new(12, 15, 4) : new(12, 45));
        f.Set("_fixture", "recorder-handoff|" + f.DirectoryPath);
        f.Enable();
        f.Fresh(Now);

        await f.Tick();
        Assert.Null(f.Worker);
        Assert.Equal("Recorded", Assert.Single(f.Ledger.Document.Entries).Phase);
        Assert.Null(f.Ledger.Document.ExpectedRecoveryDirectories);
        Assert.Contains("交接", f.Service.Automatic.Message);
        Assert.False(File.Exists(StartCommandPath(f)));

        File.WriteAllText(Path.Combine(f.DirectoryPath, "release-handoff"), "done");
        if (windowEnded)
        {
            f.Fresh(Now.AddSeconds(5));
            await f.Tick();
            Assert.Equal("Missed", f.Ledger.Document.Entries.Single(entry => entry.Key == next.Key).Phase);
            Assert.Null(f.Worker);
            Assert.False(File.Exists(StartCommandPath(f)));
            return;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        f.Fresh(Now.AddSeconds(2));
        f.ContinueClock();
        long deadline = RecorderDeadline.After(next.End - Now.AddSeconds(3));
        await f.Tick().WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForPhase(f, "Recording");
        var command = ReadStartCommand(f);
        Assert.Equal("start", command.Action);
        Assert.NotNull(command.Control);
        var entry = f.Ledger.Document.Entries.Single(entry => entry.Key == next.Key);
        Assert.Equal(entry.SessionId, command.Control.SessionId);
        Assert.Equal(next.Key, command.Control.OccurrenceId);
        Assert.InRange(command.Control.HardDeadline, deadline - Stopwatch.Frequency, deadline + Stopwatch.Frequency / 4);
        Assert.Equal(2, f.Ledger.Document.Entries.Length);
    }

    private static PlannedRecording PlanAfterCompletedLesson(Fixture f, TimeOnly nextEnd)
    {
        var plans = f.Plans(nextEnd);
        f.Ledger.Add(Guid.Empty, Date, plans[0], "Recorded", "隔离测试的上一节课已保存");
        return plans[1];
    }

    private static string StartCommandPath(Fixture f) => Path.Combine(f.DirectoryPath, "start-command.json");
    private static RecorderCommand ReadStartCommand(Fixture f) =>
        Assert.IsType<RecorderCommand>(JsonSerializer.Deserialize<RecorderCommand>(File.ReadAllText(StartCommandPath(f)), RecordingContract.Json));
}
