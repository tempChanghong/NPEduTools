using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class StudyCaptureJournalTests
{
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

    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static StudyCaptureEvent Capture(DateTimeOffset at, Guid host, string kind = "FirstSamples") =>
        new(at, host, new string('A', 64), "Daily", new(Now.AddMinutes(-60), Now.AddMinutes(60)),
            kind, "WINDOW_ACTIVE", Guid.NewGuid(), at, 1);

    [Fact]
    public async Task RestartsKeepPriorEvidenceAlongsideLiveEvents()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-diagnostics-");
        string path = Path.Combine(directory.FullName, StudyCaptureJournal.FileName);
        var clock = new Clock(Now);
        var first = Capture(Now, Guid.NewGuid());
        var second = Capture(Now.AddMinutes(1), Guid.NewGuid(), "Progress");
        try
        {
            await using (var writer = new StudyCaptureJournal(directory.FullName, clock))
            {
                writer.Record(first);
                Assert.Equal(first, Assert.Single(writer.Recent));
            }
            await using (var reader = new StudyCaptureJournal(directory.FullName, clock))
            {
                // An observation arriving during startup cannot replace prior evidence.
                reader.Record(second);
                await UntilAsync(() => reader.Recent.Count == 2);
                Assert.Equal(new[] { first, second }, reader.Recent);
            }
            Assert.Equal(new[] { first, second }, Read(path));
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    [Fact]
    public async Task CorruptFileStaysIntactAndNewEventsRemainReadableInMemory()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-diagnostics-");
        string path = Path.Combine(directory.FullName, StudyCaptureJournal.FileName);
        const string invalid = "{\"version\":1,\"events\":[null]";
        await File.WriteAllTextAsync(path, invalid);
        var item = Capture(Now, Guid.NewGuid());
        try
        {
            await using (var journal = new StudyCaptureJournal(directory.FullName, new Clock(Now)))
            {
                journal.Record(item);
                Assert.Equal(item, Assert.Single(journal.Recent));
            }
            Assert.Equal(invalid, await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    [Fact]
    public async Task DelayedAccessRetriesAndFlushesPendingEventsWithoutAnotherObservation()
    {
        var root = Directory.CreateTempSubdirectory("np-study-diagnostics-");
        string blockedDirectory = Path.Combine(root.FullName, "blocked");
        string path = Path.Combine(blockedDirectory, StudyCaptureJournal.FileName);
        await File.WriteAllTextAsync(blockedDirectory, "temporary obstruction");
        var first = Capture(Now, Guid.NewGuid());
        var second = Capture(Now.AddSeconds(1), first.HostId, "Progress");
        var clock = new Clock(Now);
        try
        {
            await using var journal = new StudyCaptureJournal(blockedDirectory, clock);
            journal.Record(first);
            journal.Record(second);
            Assert.Equal(new[] { first, second }, journal.Recent);
            await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            File.Delete(blockedDirectory);
            await UntilAsync(() => File.Exists(path));
            Assert.Equal(new[] { first, second }, Read(path));
        }
        finally
        {
            if (File.Exists(blockedDirectory)) File.Delete(blockedDirectory);
            if (Directory.Exists(blockedDirectory)) { File.Delete(path); Directory.Delete(blockedDirectory); }
            root.Delete();
        }
    }

    [Fact]
    public async Task StartupPrunesExpiredEntriesAndMaintainsAnEventLimit()
    {
        var directory = Directory.CreateTempSubdirectory("np-study-diagnostics-");
        string path = Path.Combine(directory.FullName, StudyCaptureJournal.FileName);
        var clock = new Clock(Now);
        var old = Capture(Now, Guid.NewGuid());
        var fresh = Capture(Now.AddDays(2), Guid.NewGuid());
        try
        {
            await using (var journal = new StudyCaptureJournal(directory.FullName, clock))
            {
                journal.Record(old);
                journal.Record(fresh);
            }
            clock.Now = Now.AddDays(15);
            await using (var journal = new StudyCaptureJournal(directory.FullName, clock))
            {
                await UntilAsync(() => journal.Recent.Count == 1);
                Assert.Equal(fresh, Assert.Single(journal.Recent));
            }
            Assert.Equal(fresh, Assert.Single(Read(path)));

            var host = Guid.NewGuid();
            var entries = Enumerable.Range(0, StudyCaptureJournal.MaximumEvents + 6)
                .Select(i => Capture(clock.Now.AddSeconds(i), host)).ToArray();
            await using (var journal = new StudyCaptureJournal(directory.FullName, clock))
            {
                foreach (var entry in entries) journal.Record(entry);
                Assert.Equal(entries.TakeLast(StudyCaptureJournal.MaximumEvents), journal.Recent);
            }
            Assert.Equal(entries.TakeLast(StudyCaptureJournal.MaximumEvents), Read(path));
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    private static StudyCaptureEvent[] Read(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        return json.RootElement.GetProperty("events").Deserialize<StudyCaptureEvent[]>(Protocol.Json)!;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }
}
