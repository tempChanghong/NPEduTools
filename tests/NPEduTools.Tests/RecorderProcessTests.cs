using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;
using System.Diagnostics;
using System.Reflection;

namespace NPEduTools.Tests;

[Collection(ProcessIntegrationCollection.Name)]
public sealed class RecorderProcessTests
{
    [Theory]
    [InlineData("recorder-null")]
    [InlineData("recorder-oversized")]
    [InlineData("recorder-malformed")]
    [InlineData("recorder-empty")]
    [InlineData("recorder-unknown")]
    [InlineData("recorder-missing-message")]
    [InlineData("recorder-owned-idle")]
    [InlineData("recorder-saved")]
    public async Task InvalidInitialStateFailsStartupAndStillAllowsCleanup(string mode)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        var recorder = new RecorderProcess(executable, mode);
        try
        {
            var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0,
                RecorderDeadline.After(TimeSpan.FromSeconds(8)));
            await Assert.ThrowsAsync<IOException>(() => recorder.StartAsync(
                new("synthetic", Path.GetTempPath()), control));
            Assert.Equal("Failed", recorder.State.Phase);
            Assert.NotNull(recorder.State.Error);
        }
        finally
        {
            // A malformed receipt must not fault the reader task and escape disposal.
            await recorder.DisposeAsync();
        }
        Assert.False(recorder.Alive);
    }

    [Fact]
    public async Task ReadyWorkerReceivesStartAndStopForTheCurrentSession()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, "recorder-ready");
        var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0,
            RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        await recorder.StartAsync(new("synthetic", Path.GetTempPath()), control);
        await WaitForPhaseAsync(recorder, "Recording");
        Assert.Equal("start", recorder.State.Message);
        Assert.True(control.Matches(recorder.State.Control));
        await recorder.CommandAsync("stop", control);
        await WaitForPhaseAsync(recorder, "Saved");
        Assert.Equal("stop", recorder.State.Message);
        await recorder.DisposeAsync();
        Assert.False(recorder.Alive);
    }

    [Fact]
    public async Task FailedWorkerPreservesItsStartupError()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, "recorder-failed");
        var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0,
            RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        var error = await Assert.ThrowsAsync<IOException>(() => recorder.StartAsync(
            new("synthetic", Path.GetTempPath()), control));
        Assert.Equal("fixture-startup-failed", error.Message);
        await recorder.DisposeAsync();
        Assert.False(recorder.Alive);
    }

    [Theory]
    [InlineData("recorder-busy", true)]
    [InlineData("recorder-busy-wrong-exit", false)]
    [InlineData("recorder-exit-three", false)]
    public async Task RetryableBusyRequiresBothTheStartupReceiptAndTheMatchingExitCode(string mode, bool retryable)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, mode);
        var control = new RecorderControl("Automatic", Guid.NewGuid(), "synthetic-course",
            RecorderDeadline.After(TimeSpan.FromMinutes(5)), RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        var error = await Assert.ThrowsAnyAsync<IOException>(() => recorder.StartAsync(
            new("synthetic", Path.GetTempPath()), control, () => throw new InvalidOperationException("Unexpected start confirmation")));
        if (retryable) Assert.IsType<RecorderBusyException>(error);
        else Assert.IsType<IOException>(error);
        Assert.False(recorder.StartMayHaveBeenSent);
        await recorder.DisposeAsync();
        Assert.False(recorder.Alive);
    }

    [Fact]
    public async Task AsyncConfirmationCompletesBeforeStartIsAllowedToReachTheWorker()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, "recorder-ready");
        var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = recorder.StartAsync(new("synthetic", Path.GetTempPath()), control, () =>
        {
            confirming.SetResult();
            return allowStart.Task;
        });
        try
        {
            await confirming.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(recorder.StartMayHaveBeenSent);
            Assert.Equal("Starting", recorder.State.Phase);
        }
        finally { allowStart.TrySetResult(); }
        await start;
        await WaitForPhaseAsync(recorder, "Recording");
        Assert.True(recorder.StartMayHaveBeenSent);
        Assert.Throws<InvalidOperationException>(recorder.EndUnsentPreparation);
    }

    [Fact]
    public async Task AnOutputProbeCanBeCanceledWithoutTouchingTheRecorderOrPlainDeviceProbe()
    {
        string directory = Directory.CreateTempSubdirectory("NPEduTools-output-probe-").FullName;
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable);
        using var cancel = new CancellationTokenSource();
        File.WriteAllText(Path.Combine(directory, "hold-probe"), "hold");
        var probe = recorder.ProbeAsync(directory, cancel.Token);
        try
        {
            using var waitForProbe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(Path.Combine(directory, "probe-entered"))) await Task.Delay(20, waitForProbe.Token);
            var device = await recorder.ProbeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(device.Ready);
            Assert.False(probe.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
            Assert.False(recorder.Alive);
        }
        finally
        {
            cancel.Cancel();
            try { await probe; }
            catch (OperationCanceledException) { }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("recorder-invalid-phase")]
    [InlineData("recorder-invalid-seconds")]
    [InlineData("recorder-invalid-counter")]
    public async Task InvalidStateAfterStartLeavesTheOriginalOutcomeUnconfirmed(string mode)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, mode);
        var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        await recorder.StartAsync(new("synthetic", Path.GetTempPath()), control);
        await WaitForPhaseAsync(recorder, "Unconfirmed");
        Assert.True(recorder.Alive, "invalid receipt must be rejected before the fixture exits");
        Assert.False(recorder.State.Active);
        Assert.True(control.Matches(recorder.State.Control));
        Assert.Equal(0, recorder.State.Seconds);
        Assert.Equal(0, recorder.State.Frames);
        Assert.NotNull(recorder.State.Error);
    }

    [Theory]
    [InlineData("recorder-stale-after-saved")]
    [InlineData("recorder-malformed-after-saved")]
    public async Task ConfirmedSaveSurvivesLateNonterminalOrMalformedStatus(string mode)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        string directory = Path.GetTempPath();
        await using var recorder = new RecorderProcess(executable, mode);
        var control = new RecorderControl("Automatic", Guid.NewGuid(), "synthetic-course",
            RecorderDeadline.After(TimeSpan.FromMinutes(1)), RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        string session = RecordingSessionEvidence.GetAutomaticDirectory(directory, control.SessionId);
        await recorder.StartAsync(new("synthetic", directory), control);
        await WaitForPhaseAsync(recorder, "Recording");
        await recorder.CommandAsync("stop", control);
        await WaitForPhaseAsync(recorder, "Saved");
        await recorder.DisposeAsync();

        Assert.Equal("Saved", recorder.State.Phase);
        Assert.True(control.Matches(recorder.State.Control));
        Assert.Equal(RecordingSessionEvidence.GetExpectedOutput(session, control.SessionId), recorder.State.OutputFile);
        Assert.True(recorder.State.Bytes > 0);
        Assert.Null(recorder.State.Error);
    }

    [Fact]
    public async Task IncompleteSavedReceiptLeavesTheOriginalOutcomeUnconfirmed()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        await using var recorder = new RecorderProcess(executable, "recorder-incomplete-saved");
        var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        await recorder.StartAsync(new("synthetic", Path.GetTempPath()), control);
        await WaitForPhaseAsync(recorder, "Recording");
        await recorder.CommandAsync("stop", control);
        await WaitForPhaseAsync(recorder, "Unconfirmed");

        Assert.True(control.Matches(recorder.State.Control));
        Assert.Null(recorder.State.OutputFile);
        Assert.NotNull(recorder.State.Error);
    }

    private static async Task WaitForPhaseAsync(RecorderProcess recorder, string phase)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (recorder.State.Phase != phase) await Task.Delay(20, timeout.Token);
    }

    [Theory]
    [InlineData("Automatic", "stop")]
    [InlineData("Automatic", "shorten")]
    [InlineData("Manual", "stop")]
    public async Task FinalizingWorkerDoesNotReceiveRepeatedCaptureCommands(string owner, string action)
    {
        string directory = Directory.CreateTempSubdirectory("NPEduTools-saving-commands-").FullName;
        string release = Path.Combine(directory, "release-saving");
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        var recorder = new RecorderProcess(executable, "recorder-slow-saving");
        var control = new RecorderControl(owner, Guid.NewGuid(), owner == "Automatic" ? "synthetic-course" : "",
            owner == "Automatic" ? RecorderDeadline.After(TimeSpan.FromMinutes(5)) : 0,
            RecorderDeadline.After(TimeSpan.FromSeconds(8)));
        try
        {
            await recorder.StartAsync(new("synthetic", directory), control);
            await WaitForPhaseAsync(recorder, "Recording");
            await recorder.CommandAsync("stop", control);
            await WaitForPhaseAsync(recorder, "Saving");
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.CommandAsync(action, control with { SessionId = Guid.NewGuid() }));
            // The synthetic worker deliberately does not consume stdin during
            // saving, just as the real recorder awaits finalization in its command loop.
            // Unnecessary retries must not fill that pipe or time out the scheduler.
            for (int i = 0; i < 100; i++)
                await recorder.CommandAsync(action, action == "shorten" ? control with { HardDeadline = control.HardDeadline - i } : control);
            Assert.Equal("Saving", recorder.State.Phase);
            Assert.True(control.Matches(recorder.State.Control));
            File.WriteAllText(release, "done");
            await WaitForPhaseAsync(recorder, "Saved");
            await recorder.DisposeAsync();
            Assert.Single(File.ReadAllLines(Path.Combine(directory, "stop-commands.txt")));
        }
        finally
        {
            File.WriteAllText(release, "done");
            await recorder.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task LiveWorkerWithClosedStatusPipeCannotRetainActiveStateOrReceiveContinuedLeases()
    {
        string directory = Directory.CreateTempSubdirectory("NPEduTools-recorder-eof-").FullName;
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        var recorder = new RecorderProcess(executable, "recorder-active-eof");
        try
        {
            var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
            await recorder.StartAsync(new("synthetic", directory), control);
            await WaitForPhaseAsync(recorder, "Unconfirmed");
            Assert.True(recorder.Alive, "fixture must still be alive to distinguish status EOF from process exit");
            Assert.False(recorder.State.Active);
            Assert.True(control.Matches(recorder.State.Control));
            Assert.NotNull(recorder.State.Error);
            Assert.True(recorder.StartMayHaveBeenSent);
            await Task.Delay(TimeSpan.FromSeconds(2.3));
            Assert.False(File.Exists(Path.Combine(directory, "leases-after-eof.txt")), "Host kept renewing an unconfirmed live worker");
        }
        finally { await recorder.DisposeAsync(); Directory.Delete(directory, true); }
        Assert.False(recorder.Alive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutCleanupCanBeRetriedAfterWorkerFinishes(bool concurrent)
    {
        string directory = Directory.CreateTempSubdirectory("NPEduTools-recorder-cleanup-").FullName;
        string release = Path.Combine(directory, "release-worker");
        string executable = Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe");
        var recorder = new RecorderProcess(executable, "recorder-finalizing");
        Process? process = null;
        Microsoft.Win32.SafeHandles.SafeProcessHandle? handle = null;
        try
        {
            var control = new RecorderControl("Manual", Guid.NewGuid(), "", 0,
                RecorderDeadline.After(TimeSpan.FromSeconds(8)));
            await recorder.StartAsync(new("synthetic", directory), control);
            await WaitForPhaseAsync(recorder, "Recording");
            await recorder.CommandAsync("stop", control);
            await WaitForPhaseAsync(recorder, "Saved");
            // Observe the actual owned native handle, rather than relying on GC or process-count timing.
            process = (Process)typeof(RecorderProcess).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(recorder)!;
            handle = process.SafeHandle;
            Task cleanup = recorder.DisposeAsync().AsTask();
            Task? concurrentCleanup = concurrent ? recorder.DisposeAsync().AsTask() : null;
            await cleanup;
            Assert.True(recorder.Alive); // Timeout must not kill a worker that is still finalizing.
            Assert.False(handle.IsClosed);
            File.WriteAllText(release, "done");
            if (concurrentCleanup is not null) await concurrentCleanup;
            else await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await recorder.DisposeAsync();
            Assert.False(recorder.Alive);
            Assert.True(handle.IsClosed); // A retry must finish releasing the first worker's resources.
            Assert.Equal("Saved", recorder.State.Phase);
            await recorder.DisposeAsync(); // Completed cleanup remains idempotent.
        }
        finally
        {
            File.WriteAllText(release, "done");
            await recorder.DisposeAsync();
            if (process is not null && handle is { IsClosed: false })
            {
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                process.Dispose();
            }
            Directory.Delete(directory, true);
        }
    }
}
