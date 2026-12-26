using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed partial class RecordingHandoffLifecycleTests
{
    // Only the external startup programs are simulated. The recorder uses the same
    // synthetic worker as the other handoff checks, including its stop-command log.
    private sealed class ModeEffects(RecordingService recorder) : IClassroomModeEffects
    {
        public ClassroomStartupSnapshot Actual = new(@"C:\CI\ClassIsland.exe", 1, true, @"C:\EA\ExamAware.exe", 2, false);
        public Task<ClassroomStartupSnapshot> ObserveAsync(bool connect) => Task.FromResult(Actual);
        public Task SetClassIslandAsync(ClassroomStartupSnapshot expected, bool enabled)
        {
            Actual = Actual with { ClassIslandEnabled = enabled };
            return Task.CompletedTask;
        }
        public Task SetExamAwareAsync(ClassroomStartupSnapshot expected, bool enabled)
        {
            Actual = Actual with { ExamAwareEnabled = enabled };
            return Task.CompletedTask;
        }
        public Task PauseRecordingAsync(Guid? expectedSession, Action commitPause) =>
            recorder.PauseForClassroomModeAsync(expectedSession, commitPause);
    }

    [Fact]
    public async Task ReapplyingDailyPreservesLiveLessonAndOnlyReviewedSessionCanStop()
    {
        await using var f = await Fixture.Open();
        var plans = f.Plans(new(12, 45));
        var store = new ClassroomModeStore(f.DirectoryPath);
        var effects = new ModeEffects(f.Service);
        store.Save(new(Mode: "Daily", Actual: effects.Actual, MatchesMode: true, RecentRequests: []));
        await using var modes = new ClassroomModeService(store, effects);
        f.Enable();
        f.Fresh(Now);
        var control = await f.StartWorker(plans[1], "recorder-slow-saving");
        string stops = Path.Combine(f.DirectoryPath, "stop-commands.txt");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        async Task Apply(string target, Guid? session = null)
        {
            var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "classroom.set",
                ExpectedRevision: store.State.Revision, ClassroomMode: new(target, StopAutomaticSession: session));
            Assert.Equal("Accepted", modes.Handle(request).Outcome);
            while (modes.Busy) await Task.Delay(10, deadline.Token);
        }

        await Apply("Daily");
        Assert.True(store.State.MatchesMode);
        Assert.Contains("未更改录课状态", store.State.Message);
        f.Fresh(Now.AddSeconds(2));
        await f.Tick();
        Assert.Equal(control.SessionId, f.Service.State.Control?.SessionId);
        Assert.Equal("Recording", f.Service.State.Phase);
        Assert.False(File.Exists(stops));

        // Even if the previous screen showed a match, a drifted setup needs a fresh review.
        effects.Actual = effects.Actual with { ClassIslandEnabled = false };
        await Apply("Daily");
        Assert.False(effects.Actual.ClassIslandEnabled);
        foreach (Guid? stale in new Guid?[] { null, Guid.NewGuid() })
        {
            await Apply("Exam", stale);
            Assert.Contains("当前录课已变化", store.State.Message);
            Assert.False(store.State.AutomaticPaused);
            Assert.Null(store.State.Recovery);
            Assert.Equal("Recording", f.Service.State.Phase);
            Assert.False(File.Exists(stops));
        }

        await Apply("Exam", control.SessionId);
        while (f.Worker!.State.Phase != "Saving") await Task.Delay(20, deadline.Token);
        Assert.True(store.State.AutomaticPaused);
        Assert.Equal("Exam", store.State.Mode);
        Assert.Equal("Finalizing", Assert.Single(f.Ledger.Document.Entries, e => e.SessionId == control.SessionId).Phase);
        Assert.Single(File.ReadAllLines(stops));
    }
}
