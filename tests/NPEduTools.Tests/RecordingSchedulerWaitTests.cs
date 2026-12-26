using System.Diagnostics;
using System.Reflection;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class RecordingSchedulerWaitTests
{
    [Fact]
    public async Task WaitingForOrdinaryCommandGateDoesNotDisableAutomaticRecordingAsSystemPause()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.scheduler-gate." + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Path.GetTempPath(), pipe);
        int ticks = 0;
        var service = new RecordingService(pipe, directory, () =>
        {
            Interlocked.Increment(ref ticks);
            return SchoolClockFrame.Unavailable("isolated clock unavailable; no recorder can start");
        });
        void Set(string name, object value) => typeof(RecordingService).GetField(name, flags)!.SetValue(service, value);
        var gate = (SemaphoreSlim)typeof(RecordingService).GetField("_gate", flags)!.GetValue(service)!;
        bool held = false;
        try
        {
            await gate.WaitAsync(); held = true;
            int ticksBeforeCommand = Volatile.Read(ref ticks);
            // A command can legitimately own this gate while preparing devices.
            // No worker, device, school configuration or media capture is involved.
            Set("_enabled", true); Set("_enabledAt", 1L);
            var client = Guid.NewGuid();
            long originalDeadline = RecorderDeadline.After(TimeSpan.FromSeconds(3));
            Set("_client", client);
            Set("_appLease", originalDeadline);
            await service.HandleAsync(Automatic("lease", Guid.NewGuid())).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(originalDeadline, (long)typeof(RecordingService).GetField("_appLease", flags)!.GetValue(service)!);
            await service.HandleAsync(Automatic("lease", client)).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True((long)typeof(RecordingService).GetField("_appLease", flags)!.GetValue(service)! > originalDeadline);
            await Task.Delay(TimeSpan.FromSeconds(6));
            Assert.Equal(ticksBeforeCommand, Volatile.Read(ref ticks));
            gate.Release(); held = false;
            var deadline = Stopwatch.StartNew();
            while (Volatile.Read(ref ticks) == ticksBeforeCommand && deadline.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
            Assert.True(Volatile.Read(ref ticks) > ticksBeforeCommand, "scheduler did not resume after the command gate was released");
            Assert.True(service.Automatic.Enabled, service.Automatic.Message);
            Assert.Equal("ClockPending", service.Automatic.NextState);
        }
        finally
        {
            if (held) gate.Release();
            await service.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RecoveryKeepsTickingAndRenewingWhileTheOutputProbeTimesOut()
    {
        await using var fixture = new ProbeFixture();
        await fixture.WaitForClock();
        await fixture.ConfigureRecovery();
        await fixture.WaitForProbe();
        int before = fixture.Samples;
        var timeout = Stopwatch.StartNew();
        while (fixture.Service.Automatic.Error is null && timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            Assert.Equal("Succeeded", (await fixture.Service.HandleAsync(Automatic("lease", fixture.Client))
                .WaitAsync(TimeSpan.FromSeconds(1))).Outcome);
            await Task.Delay(500);
        }
        Assert.NotNull(fixture.Service.Automatic.Error);
        Assert.True(fixture.Samples > before + 10, "scheduler stalled behind the output probe");
        Assert.True(fixture.Service.Automatic.Enabled);
        Assert.Equal("Recovering", fixture.Service.Automatic.NextState);
        Assert.Equal("Idle", fixture.Service.State.Phase);
        Assert.Empty(fixture.Service.Automatic.Recent);
    }

    [Fact]
    public async Task DisablingDuringAProbeCannotBeUndoneByItsLateSuccess()
    {
        await using var fixture = new ProbeFixture();
        await fixture.WaitForClock();
        var enable = fixture.Service.HandleAsync(Automatic("enable", fixture.Client, fixture.Options));
        try
        {
            await fixture.WaitForProbe();
            Assert.False(enable.IsCompleted);
            Assert.Equal("Succeeded", (await fixture.Service.HandleAsync(Automatic("disable", fixture.Client))
                .WaitAsync(TimeSpan.FromSeconds(1))).Outcome);
        }
        finally { fixture.ReleaseProbe(); }
        Assert.Equal("Rejected", (await enable.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.False(fixture.Service.Automatic.Enabled);
        Assert.Empty(fixture.Service.Automatic.Recent);
    }

    [Fact]
    public async Task AWaitingEnableCannotSilentlyReplaceAnAcceptedBudgetUpdate()
    {
        await using var fixture = new ProbeFixture();
        await fixture.WaitForClock();
        var update = new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic",
            Automatic: new(RecordingContract.SetBitrateBudgetAction, fixture.Client, MaximumMegabytesPerHour: 1500));
        Assert.Equal("Succeeded", (await fixture.Service.HandleAsync(update)).Outcome);
        Assert.False(fixture.Service.Automatic.Enabled);

        var enable = fixture.Service.HandleAsync(Automatic("enable", fixture.Client, fixture.Options));
        try
        {
            await fixture.WaitForProbe();
            Assert.False(enable.IsCompleted);
            var response = await fixture.Service.HandleAsync(update).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal("Rejected", response.Outcome);
            Assert.Contains("正在启用", response.Message);
        }
        finally { fixture.ReleaseProbe(); }
        Assert.Equal("Succeeded", (await enable.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal("Succeeded", (await fixture.Service.HandleAsync(update)).Outcome);
    }

    [Theory]
    [InlineData(RecordingContract.UpdateNextOptions)]
    [InlineData(RecordingContract.CheckNextOptions)]
    public void NextSettingsRequireExactlyOneValidOptionsSnapshot(string action)
    {
        var options = new RecordingOptions("synthetic", Path.GetTempPath());
        var request = Automatic(action, Guid.NewGuid(), options);
        Assert.Null(Protocol.Validate(request));
        foreach (var invalid in new[] { request.Automatic! with { Options = null },
            request.Automatic! with { Options = options with { Display = "" } },
            request.Automatic! with { MaximumMegabytesPerHour = 1000 },
            request.Automatic! with { SessionId = Guid.NewGuid() } })
            Assert.Equal("InvalidAutomaticCommand", Protocol.Validate(request with { Automatic = invalid }));
    }

    [Fact]
    public async Task NextOptionsArePreflightedAndAppliedOnlyToTheOwningAutomaticSession()
    {
        await using var fixture = new ProbeFixture();
        await fixture.WaitForClock();
        var options = fixture.Options with { FramesPerSecond = 15, MaximumHeight = 720,
            OutputDirectory = Path.Combine(fixture.Options.OutputDirectory, "next"), MaximumMegabytesPerHour = 1500 };
        var update = Automatic(RecordingContract.UpdateNextOptions, fixture.Client, options);
        var check = Automatic(RecordingContract.CheckNextOptions, fixture.Client, options);
        var service = fixture.Service;
        Assert.Equal("Rejected", (await service.HandleAsync(update)).Outcome);
        fixture.ReleaseProbe();
        Assert.Equal("Succeeded", (await service.HandleAsync(Automatic("enable", fixture.Client, fixture.Options))).Outcome);
        Assert.Equal("Rejected", (await service.HandleAsync(Automatic(RecordingContract.UpdateNextOptions, Guid.NewGuid(), options))).Outcome);
        Assert.Equal("RecordingOptionsDiffer", (await service.HandleAsync(check)).ErrorCode);
        var skip = Automatic("skip-day", fixture.Client);
        var today = new DateOnly(2031, 4, 7);
        Assert.Equal("InvalidAutomaticCommand", Protocol.Validate(skip));
        var yesterday = skip with { Automatic = skip.Automatic! with { SessionId = Guid.Empty, ExpectedDate = today.AddDays(-1) } };
        Assert.Null(Protocol.Validate(yesterday));
        Assert.Equal("SchoolDateChanged", (await service.HandleAsync(yesterday)).ErrorCode);
        Assert.Null(service.Automatic.SkipDate);
        var current = skip with { Automatic = skip.Automatic! with { SessionId = Guid.Empty, ExpectedDate = today } };
        Assert.Equal("Succeeded", (await service.HandleAsync(current)).Outcome);
        var skipped = service.Automatic.SkipDate;
        Assert.NotNull(skipped);
        Assert.Equal("Succeeded", (await service.HandleAsync(update)).Outcome);
        Assert.Equal(options, fixture.CurrentOptions);
        Assert.Equal("Succeeded", (await service.HandleAsync(check)).Outcome);
        var unavailable = options with { Microphone = true };
        Assert.Equal("Rejected", (await service.HandleAsync(Automatic(RecordingContract.UpdateNextOptions, fixture.Client, unavailable))).Outcome);
        Assert.Equal(options, fixture.CurrentOptions);
        Assert.Equal(skipped, service.Automatic.SkipDate);
        Assert.True(service.Automatic.Enabled);
        Assert.Equal("Idle", service.State.Phase);
    }

    [Fact]
    public async Task DisableDuringSettingsProbeCannotReplaceOptionsOrRestartTheSchedule()
    {
        await using var fixture = new ProbeFixture();
        await fixture.WaitForClock();
        var original = fixture.Options with { OutputDirectory = Path.Combine(fixture.Options.OutputDirectory, "original") };
        var service = fixture.Service;
        Assert.Equal("Succeeded", (await service.HandleAsync(Automatic("enable", fixture.Client, original))).Outcome);
        var update = service.HandleAsync(Automatic(RecordingContract.UpdateNextOptions, fixture.Client, fixture.Options));
        try
        {
            await fixture.WaitForProbe();
            Assert.False(update.IsCompleted);
            Assert.Equal("Succeeded", (await service.HandleAsync(Automatic("disable", fixture.Client)).WaitAsync(TimeSpan.FromSeconds(1))).Outcome);
        }
        finally { fixture.ReleaseProbe(); }
        Assert.Equal("Rejected", (await update.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(original, fixture.CurrentOptions);
        Assert.False(service.Automatic.Enabled);
    }

    private static HostRequest Automatic(string action, Guid client, RecordingOptions? options = null) =>
        new(Protocol.Version, Guid.NewGuid(), "recording.automatic", Automatic: new(action, client, options));

    private sealed class ProbeFixture : IAsyncDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly DateTimeOffset Noon = new(2031, 4, 7, 12, 0, 0, TimeSpan.Zero);
        private readonly string _directory = Directory.CreateTempSubdirectory("npedutools-output-probe-").FullName;
        private readonly Guid _clockConnection = Guid.NewGuid(), _clockBridge = Guid.NewGuid();
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly string _book;
        private int _samples;
        public int Samples => Volatile.Read(ref _samples);
        public Guid Client { get; } = Guid.NewGuid();
        public RecordingService Service { get; }
        public RecordingOptions Options { get; }
        public RecordingOptions CurrentOptions => Read<RecordingOptions>("_options");

        public ProbeFixture()
        {
            Service = new("NPEduTools.Test.output-probe." + Guid.NewGuid().ToString("N"), _directory, () =>
                new(_clockConnection, _clockBridge, Interlocked.Increment(ref _samples), 0,
                    Noon + _watch.Elapsed, 0, "Advancing", "测试时钟"));
            Set("_executable", Path.Combine(AppContext.BaseDirectory, "GuardFixture", "NPEduTools.GuardFixture.exe"));
            Options = new("synthetic", _directory, SystemAudio: false, Microphone: false);
            _book = Read<string>("_bookPath");
            var book = RecordingPlanBook.Create() with { Recurring = [], Dated = [] };
            new RecordingPlanBookStore(_book).Save(book);
            File.WriteAllText(Path.Combine(_directory, "hold-probe"), "hold");
        }

        private T Read<T>(string field) => (T)typeof(RecordingService).GetField(field, Flags)!.GetValue(Service)!;
        private void Set(string field, object value) => typeof(RecordingService).GetField(field, Flags)!.SetValue(Service, value);

        public Task WaitForClock() => WaitFor(() => Read<SchoolClockTracker>("_clock").Read(Stopwatch.GetElapsedTime(0)).CanStart);
        public Task WaitForProbe() => WaitFor(() => File.Exists(Path.Combine(_directory, "probe-entered")));
        public void ReleaseProbe() => File.WriteAllText(Path.Combine(_directory, "release-probe"), "release");

        public async Task ConfigureRecovery()
        {
            var gate = Read<SemaphoreSlim>("_gate");
            await gate.WaitAsync();
            try
            {
                Set("_client", Client);
                Set("_options", Options);
                Set("_enabled", true);
                Set("_enabledAt", Stopwatch.GetTimestamp());
                Set("_appLease", RecorderDeadline.After(TimeSpan.FromSeconds(12)));
                Set("_automaticRecoveryUntil", RecorderDeadline.After(TimeSpan.FromSeconds(30)));
                Set("_recoveryLeaseSince", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
            }
            finally { gate.Release(); }
        }

        private static async Task WaitFor(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition()) await Task.Delay(25, timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            File.Delete(_book);
            Directory.Delete(_directory, true);
        }
    }
}
