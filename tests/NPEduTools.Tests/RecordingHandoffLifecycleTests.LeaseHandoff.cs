using System.Diagnostics;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed partial class RecordingHandoffLifecycleTests
{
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
