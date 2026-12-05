using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class StudyReportCheckpointStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly StudyReportRecoveryKey Key = new(new string('A', 64), "Daily",
        new(Now.AddHours(-1), Now.AddHours(1)));

    [Fact]
    public async Task OlderWallTimeCanCarryMoreSamplesAndCompletionWinsEqualProgress()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-checkpoints-");
        var session = Guid.NewGuid();
        var first = Checkpoint(session, 300, Now);
        var later = Checkpoint(session, 600, Now.AddMinutes(-5));
        var complete = Checkpoint(session, 600, Now.AddMinutes(-10), complete: true);
        try
        {
            await using (var writer = new StudyReportCheckpointStore(directory.FullName, new Clock(Now)))
            {
                writer.Record(first);
                writer.Record(later);
                writer.Record(complete);
                writer.Record(Checkpoint(session, 599, Now.AddMinutes(10), complete: true));
                writer.Record(Checkpoint(session, 600, Now.AddMinutes(20)));
                Assert.True(Assert.Single(writer.Read(Key)).Report.Complete);
            }
            await using (var reader = new StudyReportCheckpointStore(directory.FullName, new Clock(Now)))
            {
                await UntilAsync(() => reader.IsLoaded);
                var restored = Assert.Single(reader.Read(Key));
                Assert.Equal(complete.RecordedUtc, restored.RecordedUtc);
                Assert.True(restored.Report.Complete);
                Assert.Equal(600, restored.Report.Raw.SampledSeconds);
                Assert.Equal(300, restored.Report.Estimated!.SampledSeconds);
                Assert.Equal("ESTIMATE_UNAVAILABLE", restored.Report.EstimateReason);
                Assert.Null(restored.Report.ReferenceNote);
            }
        }
        finally { Clean(directory); }
    }

    [Fact]
    public async Task RecoveryKeepsSeparateKeysAndMergesTheLargestCheckpointDuringDelayedLoad()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-checkpoints-");
        string path = Path.Combine(directory.FullName, StudyReportCheckpointStore.FileName);
        var clock = new Clock(Now);
        var session = Guid.NewGuid();
        var saved = Checkpoint(session, 960, Now);
        var exam = saved with { Key = Key with { Mode = "Exam" } };
        var otherClass = saved with { Key = Key with { ScopeHash = new string('B', 64) } };
        var laterWindow = saved with { Key = Key with { Window = new(Now.AddHours(1), Now.AddHours(2)) } };
        try
        {
            await using (var writer = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                writer.Record(saved);
                writer.Record(exam);
                writer.Record(otherClass);
                writer.Record(laterWindow);
            }
            byte[] previous = await File.ReadAllBytesAsync(path);
            await File.WriteAllTextAsync(path, "{\"version\":1,\"checkpoints\":[null]");
            await using (var reader = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                reader.Record(Checkpoint(session, 900, Now.AddMinutes(5)));
                await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(reader.IsLoaded);
                Assert.Equal(900, Assert.Single(reader.Read(Key)).Report.Raw.SampledSeconds);
                await File.WriteAllBytesAsync(path, previous);
                await UntilAsync(() => reader.IsLoaded);
                Assert.Equal(960, Assert.Single(reader.Read(Key)).Report.Raw.SampledSeconds);
                Assert.Single(reader.Read(exam.Key));
                Assert.Single(reader.Read(otherClass.Key));
                Assert.Single(reader.Read(laterWindow.Key));
                Assert.Empty(reader.Read(Key with { ScopeHash = new string('C', 64) }));
            }
        }
        finally { Clean(directory); }
    }

    [Fact]
    public async Task UnreadableCheckpointDoesNotEraseOriginalOrReportLoaded()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-checkpoints-");
        string path = Path.Combine(directory.FullName, StudyReportCheckpointStore.FileName);
        const string invalid = "{\"version\":2,\"checkpoints\":[]}";
        await File.WriteAllTextAsync(path, invalid);
        var clock = new Clock(Now);
        try
        {
            await using (var store = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                store.Record(Checkpoint(Guid.NewGuid(), 60, Now));
                await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(store.IsLoaded);
                Assert.Single(store.Read(Key));
            }
            Assert.Equal(invalid, await File.ReadAllTextAsync(path));
        }
        finally { Clean(directory); }
    }

    [Fact]
    public async Task TemporaryWriteFailureRetriesWithoutAnotherRecordAndRejectsInvalidStatistics()
    {
        var root = Directory.CreateTempSubdirectory("np-study-checkpoints-");
        string blocked = Path.Combine(root.FullName, "blocked");
        await File.WriteAllTextAsync(blocked, "occupied");
        var clock = new Clock(Now);
        var item = Checkpoint(Guid.NewGuid(), 420, Now);
        var invalid = item with { Report = item.Report with { Raw = item.Report.Raw with { SampledSeconds = double.PositiveInfinity } } };
        try
        {
            await using var writer = new StudyReportCheckpointStore(blocked, clock);
            writer.Record(invalid);
            writer.Record(item with { Report = item.Report with { ElapsedSeconds = 1 } });
            Assert.Empty(writer.Read(Key));
            writer.Record(item);
            await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            File.Delete(blocked);
            await UntilAsync(() => File.Exists(Path.Combine(blocked, StudyReportCheckpointStore.FileName)));
            Assert.True(writer.IsLoaded);
            Assert.Equal(420, Assert.Single(writer.Read(Key)).Report.Raw.SampledSeconds);
        }
        finally
        {
            if (File.Exists(blocked)) File.Delete(blocked);
            if (Directory.Exists(blocked)) Clean(new DirectoryInfo(blocked));
            root.Delete();
        }
    }

    [Fact]
    public async Task PrunesExpiredEntriesAndCapsSessionCountAcrossRestarts()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-checkpoints-");
        var clock = new Clock(Now);
        var entries = Enumerable.Range(0, StudyReportCheckpointStore.MaximumCheckpoints + 3)
            .Select(i => Checkpoint(Guid.NewGuid(), 60, Now.AddSeconds(i))).ToArray();
        try
        {
            await using (var writer = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                foreach (var entry in entries) writer.Record(entry);
                Assert.Equal(StudyReportCheckpointStore.MaximumCheckpoints, writer.Read(Key).Count);
            }
            await using (var reader = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                await UntilAsync(() => reader.IsLoaded);
                Assert.Equal(entries.TakeLast(StudyReportCheckpointStore.MaximumCheckpoints).Select(item => item.Report.SessionId),
                    reader.Read(Key).Select(item => item.Report.SessionId));
            }
            clock.Now = Now.AddDays(15);
            await using (var reader = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                await UntilAsync(() => reader.IsLoaded);
                Assert.Empty(reader.Read(Key));
            }
        }
        finally { Clean(directory); }
    }

    private static StudyReportCheckpoint Checkpoint(Guid session, double samples, DateTimeOffset at, bool complete = false) =>
        new(Guid.NewGuid(), at, Key, 0, new(session, complete, samples + 30, 0, (long)(samples * 10), 0,
            new("dBFS", samples, -35, -10, samples, 0, 0, [new(0, samples, -35, -10)]),
            new("estimated-dB(A)", samples / 2, 51, 70, 0, 0, 0, [new(0, samples / 2, 51, 70)]),
            "original-diagnostic", "original-reference-note"));

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public TaskCompletionSource RetryScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = System.CreateTimer(callback, state, dueTime, period);
            RetryScheduled.TrySetResult();
            return timer;
        }
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!predicate()) await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }

    private static void Clean(DirectoryInfo directory)
    {
        File.Delete(Path.Combine(directory.FullName, StudyReportCheckpointStore.FileName));
        directory.Delete();
    }
}
