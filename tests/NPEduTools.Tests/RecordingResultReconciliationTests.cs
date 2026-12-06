using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

[Collection(ProcessIntegrationCollection.Name)]
public sealed class RecordingResultReconciliationTests
{
    private static readonly DateOnly Day = new(2031, 4, 7);
    private static readonly DateTimeOffset Noon = new(Day.ToDateTime(new(12, 0)), TimeSpan.Zero);
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const string OldPipeLoss = "录制状态连接提前结束；当前状态未确认，请检查输出文件和保留片段。录制器将按截止或租约结束。";

    [Fact]
    public async Task ARestartReconcilesOnlyTheExactProvenSessionAndKeepsKnownFailures()
    {
        using var fixture = new EvidenceFixture();
        var exact = fixture.Seed(0, "Unconfirmed");
        var different = fixture.Seed(1, "Unconfirmed");
        var failed = fixture.Seed(2, "Failed");
        var legacyPipeLoss = fixture.Seed(3, "Failed", OldPipeLoss);
        var moved = fixture.Seed(4, "Unconfirmed");
        string otherRoot = Path.Combine(fixture.Directory, "other-output");
        fixture.Ledger.Update(moved.SessionId, "Unconfirmed", state: new("Unconfirmed", "fixture",
            RecoveryDirectory: RecordingSessionEvidence.GetAutomaticDirectory(otherRoot, moved.SessionId)));
        string saved = fixture.WriteSaved(exact);
        fixture.WriteSaved(different, Guid.NewGuid());
        fixture.WriteSaved(failed, withPart: true);
        string legacySaved = fixture.WriteSaved(legacyPipeLoss);
        fixture.WriteSaved(moved, root: otherRoot);

        await using var service = fixture.Open();
        await WaitUntil(() => service.Automatic.Recent.Count(entry => entry.Phase == "Recorded") == 2 &&
            service.Automatic.Recent.Any(entry => entry.SessionId == failed.SessionId && entry.HasRecoverableParts));
        var entries = service.Automatic.Recent.ToDictionary(entry => entry.SessionId);
        Assert.Equal(5, entries.Count);
        Assert.Equal(saved, entries[exact.SessionId].OutputFile);
        Assert.Equal(legacySaved, entries[legacyPipeLoss.SessionId].OutputFile);
        Assert.Equal("Unconfirmed", entries[different.SessionId].Phase);
        Assert.Equal("Unconfirmed", entries[moved.SessionId].Phase);
        Assert.Equal("Failed", entries[failed.SessionId].Phase);
        Assert.True(entries[failed.SessionId].HasRecoverableParts);
        Assert.Null(entries[different.SessionId].OutputFile);
        Assert.Null(entries[failed.SessionId].OutputFile);
        fixture.Ledger.Load();
        Assert.Equal("Recorded", fixture.Ledger.Document.Entries.Single(entry => entry.SessionId == exact.SessionId).Phase);
        Assert.Null(entries[moved.SessionId].OutputFile);
        Assert.Equal(5, fixture.Ledger.Document.Entries.Length);
    }

    [Fact]
    public async Task AnUnavailableOutputVolumeDoesNotHoldUpAnotherVolumeOrHostShutdown()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new EvidenceFixture();
        var local = fixture.Seed(0, "Interrupted");
        var stalled = fixture.Seed(1, "Unconfirmed", root: @"\\npedutools-fixture.invalid\recordings");
        fixture.WriteSaved(local);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = fixture.Open(entry =>
        {
            if (entry.SessionId != stalled.SessionId) return RecordingSessionEvidence.Inspect(entry);
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            try { release.Wait(TimeSpan.FromSeconds(12)); return default; }
            finally { finished.TrySetResult(); }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntil(() => service.Automatic.Recent.Single(entry => entry.SessionId == local.SessionId).Phase == "Recorded");
            Assert.Equal("Unconfirmed", service.Automatic.Recent.Single(entry => entry.SessionId == stalled.SessionId).Phase);
            Assert.False(finished.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            try { await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)); }
            finally
            {
                release.Set();
                if (entered.Task.IsCompleted) await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task LiveStatusPipeLossRecoversTheSameExecutionAfterTheRecorderSaves()
    {
        using var fixture = new EvidenceFixture();
        await using var service = fixture.Open();
        var ledger = Field<RecordingExecutionLedger>(service, "_ledger");
        var gate = Field<SemaphoreSlim>(service, "_gate");
        var plan = fixture.Plan(0);
        var worker = new RecorderProcess(Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe"),
            "recorder-outcome-lost");
        var release = Path.Combine(fixture.Directory, "release-outcome");
        RecordingExecution entry;
        try
        {
            await gate.WaitAsync();
            try
            {
                entry = ledger.Add(Guid.Empty, Day, plan, "Starting", "fixture", recordingRoot: fixture.Directory);
                typeof(RecordingService).GetField("_worker", Private)!.SetValue(service, worker);
                typeof(RecordingService).GetField("_activePlan", Private)!.SetValue(service, plan);
                var control = new RecorderControl("Automatic", entry.SessionId, entry.Key,
                    RecorderDeadline.After(TimeSpan.FromMinutes(1)), RecorderDeadline.After(TimeSpan.FromSeconds(8)));
                await worker.StartAsync(new("synthetic", fixture.Directory), control);
            }
            finally { gate.Release(); }

            await WaitUntil(() => service.Automatic.Recent.SingleOrDefault()?.Phase == "Unconfirmed");
            var pending = Assert.Single(service.Automatic.Recent);
            Assert.Equal(entry.SessionId, pending.SessionId);
            Assert.Null(pending.OutputFile);
            Assert.True(ledger.Contains(Guid.Empty, plan));

            File.WriteAllText(release, "finish");
            await WaitUntil(() => service.Automatic.Recent.SingleOrDefault()?.Phase == "Recorded" && service.State.Phase == "Saved");
            var recovered = Assert.Single(service.Automatic.Recent);
            Assert.Equal(entry.SessionId, recovered.SessionId);
            Assert.Equal(entry.Key, recovered.Key);
            Assert.Equal(fixture.ExpectedOutput(entry), recovered.OutputFile);
            Assert.Equal("Saved", service.State.Phase);
            Assert.Equal(recovered.OutputFile, service.State.OutputFile);
            Assert.Single(ledger.Document.Entries);
        }
        finally { File.WriteAllText(release, "finish"); }
    }

    [Fact]
    public async Task TailProbeKeepsCheckingLateRecoveryAfterFastRetriesAreExhausted()
    {
        using var fixture = new EvidenceFixture();
        var entry = fixture.Seed(0, "Unconfirmed");
        int calls = 0;
        await using var service = fixture.Open(candidate =>
        {
            Interlocked.Increment(ref calls);
            return RecordingSessionEvidence.Inspect(candidate);
        }, retryDelays: [0], tailInterval: TimeSpan.FromMilliseconds(250));
        // The initial probe and at least one post-retry tail probe must run before the
        // storage recovers; otherwise this would only exercise the fast retry.
        await WaitUntil(() => Volatile.Read(ref calls) >= 2);
        Assert.Equal("Unconfirmed", service.Automatic.Recent.Single().Phase);
        string output = fixture.WriteSaved(entry);
        await WaitUntil(() => service.Automatic.Recent.Single().Phase == "Recorded");
        Assert.Equal(output, service.Automatic.Recent.Single().OutputFile);
    }

    [Fact]
    public async Task ManualRecheckWakesAVolumeDuringALongTailCooldown()
    {
        using var fixture = new EvidenceFixture();
        var target = fixture.Seed(0, "Unconfirmed");
        var other = fixture.Seed(1, "Unconfirmed");
        int calls = 0;
        var firstProbeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = fixture.Open(candidate =>
        {
            var finding = RecordingSessionEvidence.Inspect(candidate);
            if (candidate.SessionId == target.SessionId && Interlocked.Increment(ref calls) == 1)
                firstProbeFinished.TrySetResult();
            return finding;
        }, retryDelays: [0], tailInterval: TimeSpan.FromMinutes(10));
        await firstProbeFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Unconfirmed", service.Automatic.Recent.Single(entry => entry.SessionId == target.SessionId).Phase);
        fixture.WriteSaved(target);
        var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic",
            Automatic: new("recheck", Guid.NewGuid(), SessionId: target.SessionId));
        Assert.Null(Protocol.Validate(request));
        Assert.NotNull(Protocol.Validate(request with
            { Automatic = request.Automatic! with { SessionId = Guid.Empty } }));
        var response = await service.HandleAsync(request);
        Assert.Equal("Succeeded", response.Outcome);
        await WaitUntil(() => service.Automatic.Recent.Single(entry => entry.SessionId == target.SessionId).Phase == "Recorded");
        Assert.Equal("Unconfirmed", service.Automatic.Recent.Single(entry => entry.SessionId == other.SessionId).Phase);
    }

    [Fact]
    public async Task RepeatedManualRechecksNeverRunParallelProbesOnAStalledVolume()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new EvidenceFixture();
        var local = fixture.Seed(0, "Interrupted");
        var stalled = fixture.Seed(1, "Unconfirmed", root: @"\\npedutools-fixture.invalid\recordings");
        fixture.WriteSaved(local);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = fixture.Open(candidate =>
        {
            if (candidate.SessionId != stalled.SessionId) return RecordingSessionEvidence.Inspect(candidate);
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            try { release.Wait(TimeSpan.FromSeconds(12)); return default; }
            finally { finished.TrySetResult(); }
        }, retryDelays: [0], tailInterval: TimeSpan.FromMinutes(10));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int index = 0; index < 5; index++)
            {
                var response = await service.HandleAsync(new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic",
                    Automatic: new("recheck", Guid.NewGuid(), SessionId: stalled.SessionId)));
                Assert.Equal("Succeeded", response.Outcome);
            }
            // A healthy volume reconciles on its own while the stalled probe is running.
            await WaitUntil(() => service.Automatic.Recent.Single(entry => entry.SessionId == local.SessionId).Phase == "Recorded");
            Assert.Equal("Unconfirmed", service.Automatic.Recent.Single(entry => entry.SessionId == stalled.SessionId).Phase);
            Assert.False(finished.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            try { await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)); }
            finally
            {
                release.Set();
                if (entered.Task.IsCompleted) await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static T Field<T>(RecordingService service, string field) =>
        (T)typeof(RecordingService).GetField(field, Private)!.GetValue(service)!;

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    private sealed class EvidenceFixture : IDisposable
    {
        public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("NPEduTools-result-").FullName;
        public RecordingExecutionLedger Ledger => _ledger;
        private readonly RecordingExecutionLedger _ledger;

        public EvidenceFixture() => _ledger = new(Path.Combine(Directory, "recording-executions.json"));

        public PlannedRecording Plan(int number)
        {
            var book = RecordingPlanBook.Create() with
            {
                Recurring = [], Dated = [new(Guid.NewGuid(), $"课次 {number}", Day,
                    TimeOnly.FromDateTime(Noon.AddHours(number).DateTime), TimeOnly.FromDateTime(Noon.AddHours(number + 1).DateTime))]
            };
            return CalendarRecordingPlanner.Build(book, Day, null).Single();
        }

        public RecordingExecution Seed(int number, string phase, string reason = "fixture", string? root = null) =>
            Ledger.Add(Guid.Empty, Day, Plan(number), phase, reason, recordingRoot: root ?? Directory);

        public string ExpectedOutput(RecordingExecution entry) => Path.Combine(Directory, $"自动微课-{entry.SessionId:N}.mp4");

        public string WriteSaved(RecordingExecution entry, Guid? differentSession = null, string? root = null, bool withPart = false)
        {
            string session = RecordingSessionEvidence.GetAutomaticDirectory(root ?? Directory, entry.SessionId);
            string output = RecordingSessionEvidence.GetExpectedOutput(session, entry.SessionId)!;
            System.IO.Directory.CreateDirectory(session);
            File.WriteAllBytes(output, [1, 2, 3, 4]);
            string[] parts = withPart ? ["part-0001.mkv"] : [];
            if (withPart) File.WriteAllBytes(Path.Combine(session, parts[0]), [5]);
            var state = new RecordingState("Saved", "fixture", Bytes: 4, OutputFile: output, RecoveryDirectory: session,
                Control: new("Automatic", differentSession ?? entry.SessionId, entry.Key, 0, 0));
            File.WriteAllText(Path.Combine(session, "session.json"), JsonSerializer.Serialize(new { version = 1, output, parts, state }, RecordingContract.Json));
            return output;
        }

        public RecordingService Open(Func<RecordingExecution, RecordingSessionFinding>? inspect = null,
            int[]? retryDelays = null, TimeSpan? tailInterval = null) => new(
            inspect ?? RecordingSessionEvidence.Inspect, "NPEduTools.Test.result-recovery." + Guid.NewGuid().ToString("N"), Directory,
            () => SchoolClockFrame.Unavailable("隔离测试无需上课时钟"),
            evidenceRetryDelays: retryDelays, evidenceTailInterval: tailInterval);

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
