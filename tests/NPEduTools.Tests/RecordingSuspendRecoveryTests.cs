using System.Diagnostics;
using System.Reflection;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class RecordingSuspendRecoveryTests
{
    private static readonly DateTimeOffset Noon = new(2031, 4, 7, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchedulerPauseRequiresFreshSchoolTimeAndTheSameClientInEitherArrivalOrder(bool leaseArrivesFirst)
    {
        await using var f = await Fixture.Open();
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        if (leaseArrivesFirst)
            Assert.Equal("Succeeded", (await f.Command("lease")).Outcome);

        await f.ObserveSchedulerGap();
        f.AssertRecovering();
        Assert.False(f.Clock.Read(Stopwatch.GetElapsedTime(0)).CanStart);

        // Ticking the same cached ClassIsland frame cannot restore time continuity.
        await f.Tick();
        f.AssertRecovering();

        f.AcceptFreshClock(Noon.AddSeconds(1));
        if (!leaseArrivesFirst)
        {
            long lease = f.Field<long>("_appLease");
            await f.Command("lease", Guid.NewGuid());
            Assert.Equal(lease, f.Field<long>("_appLease"));
            await f.Tick();
            f.AssertRecovering();
        }
        // An early receipt cannot prove that the App is responsive after the pause was detected.
        Assert.Equal("Succeeded", (await f.Command("lease")).Outcome);

        await f.Tick();
        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("Ready", f.Automatic.NextState);
        Assert.Equal("下一节", f.Automatic.Next?.Subject);
        Assert.Equal(0L, f.Field<long>("_automaticRecoveryUntil"));
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Fact]
    public async Task AStillValidPrePauseLeaseDoesNotAuthorizeRecoveryWithFreshSchoolTimeAlone()
    {
        await using var f = await Fixture.Open();
        f.ArmLease(secondsSinceRenewal: 5);
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap(seconds: 6);
        f.AssertRecovering();

        f.AcceptFreshClock(Noon.AddSeconds(1));
        Assert.True(f.Clock.Read(Stopwatch.GetElapsedTime(0)).CanStart);
        await f.Tick();
        Assert.True(f.Field<long>("_appLease") > Stopwatch.GetTimestamp());
        f.AssertRecovering();

        await f.Command("lease", Guid.NewGuid());
        await f.Tick();
        f.AssertRecovering();

        Assert.Equal("Succeeded", (await f.Command("lease")).Outcome);
        await f.Tick();
        Assert.Equal("Ready", f.Automatic.NextState);
        Assert.Equal("下一节", f.Automatic.Next?.Subject);
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Fact]
    public async Task ASecondSchedulerGapDoesNotExtendTheOriginalRecoveryDeadline()
    {
        await using var f = await Fixture.Open();
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        long observedTick = await f.ObserveSchedulerGap(seconds: 7, observedSecondsAgo: 7);
        f.AssertRecovering();
        long deadline = f.Field<long>("_automaticRecoveryUntil");
        Assert.Equal(observedTick + 30 * Stopwatch.Frequency, deadline);

        await f.ObserveSchedulerGap(seconds: 7);
        f.AssertRecovering();
        Assert.Equal(deadline, f.Field<long>("_automaticRecoveryUntil"));
    }

    [Fact]
    public async Task ExpiredRecoveryCannotBeReopenedByAHeartbeatFromTheOriginalClient()
    {
        await using var f = await Fixture.Open();
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        f.AssertRecovering();

        f.Set("_automaticRecoveryUntil", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        await f.Command("lease");
        f.AcceptFreshClock(Noon.AddSeconds(1));
        await f.Tick();

        Assert.False(f.Automatic.Enabled);
        Assert.Equal("ReviewRequired", f.Automatic.NextState);
        Assert.Null(f.Automatic.Next);
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Fact]
    public async Task DisablingDuringRecoveryClearsTheIntentAndDiscardsLateHeartbeats()
    {
        await using var f = await Fixture.Open();
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        f.AssertRecovering();
        Assert.Equal("Succeeded", (await f.Command("disable")).Outcome);

        await f.Command("lease");
        f.AcceptFreshClock(Noon.AddSeconds(1));
        await f.Tick();

        Assert.False(f.Automatic.Enabled);
        Assert.Equal("Disabled", f.Automatic.NextState);
        Assert.Equal(0L, f.Field<long>("_automaticRecoveryUntil"));
        Assert.Equal(0L, f.Field<long>("_pendingAutomaticLease"));
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Fact]
    public async Task AbnormalDateChangeDuringRecoveryRequiresExplicitReview()
    {
        await using var f = await Fixture.Open();
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        f.AssertRecovering();
        await f.Command("lease");

        f.AcceptFreshClock(Noon.AddDays(1));
        await f.Tick();

        Assert.True(f.Clock.Read(Stopwatch.GetElapsedTime(0)).DateNeedsReview);
        Assert.False(f.Automatic.Enabled);
        Assert.Equal("ReviewRequired", f.Automatic.NextState);
        Assert.Null(f.Automatic.Next);
        Assert.Empty(f.Ledger.Document.Entries);

        f.RemoteExamPaused = true;
        Assert.True(f.Automatic.SuspendedByMode);
        Assert.Equal("ReviewRequired", f.Automatic.NextState);
        Assert.Contains("学校日期发生跳变", f.Automatic.Message);
    }

    [Fact]
    public async Task NormalMidnightDoesNotCarryThePreviousDaysSkipForwardDuringRecovery()
    {
        await using var f = await Fixture.Open();
        var midnight = Noon.Date.AddDays(1);
        var tomorrow = new DateTimeOffset(midnight, TimeSpan.Zero);
        f.SavePlan(DateOnly.FromDateTime(midnight));
        f.Ledger.SkipDate(DateOnly.FromDateTime(Noon.Date));
        f.ArmExpiredLease();
        f.AcceptFreshClock(tomorrow.AddSeconds(-.75));
        await f.ObserveSchedulerGap();
        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("SkippedToday", f.Automatic.NextState);
        Assert.True(f.Field<long>("_automaticRecoveryUntil") > Stopwatch.GetTimestamp());
        await f.Command("lease");

        f.AcceptFreshClock(tomorrow);
        await f.Tick();

        Assert.False(f.Clock.Read(Stopwatch.GetElapsedTime(0)).DateNeedsReview);
        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("Ready", f.Automatic.NextState);
        Assert.Equal(midnight.Date, f.Automatic.Next?.Start.Date);
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Fact]
    public async Task TodaySkipKeepsItsPriorityWhileTheSameClientAndClockRecover()
    {
        await using var f = await Fixture.Open();
        f.Ledger.SkipDate(DateOnly.FromDateTime(Noon.Date));
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        await f.Command("lease");
        f.AcceptFreshClock(Noon.AddSeconds(1));
        await f.Tick();

        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("SkippedToday", f.Automatic.NextState);
        Assert.Equal(0L, f.Field<long>("_automaticRecoveryUntil"));
        Assert.Equal(DateOnly.FromDateTime(Noon.Date), f.Ledger.Document.SkipDate);
        Assert.Empty(f.Ledger.Document.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModePauseContinuesAfterRecoveringTheSameClientAndClock(bool remoteExam)
    {
        await using var f = await Fixture.Open();
        f.ClassroomPaused = !remoteExam;
        f.RemoteExamPaused = remoteExam;
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        Assert.Equal("Suspended", f.Automatic.NextState);
        await f.Command("lease");
        f.AcceptFreshClock(Noon.AddSeconds(1));
        await f.Tick();

        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("Suspended", f.Automatic.NextState);
        Assert.Equal(0L, f.Field<long>("_automaticRecoveryUntil"));
        Assert.Null(f.Automatic.Next);
        Assert.Empty(f.Ledger.Document.Entries);

        f.ClassroomPaused = f.RemoteExamPaused = false;
        await f.Tick();
        Assert.Equal("Ready", f.Automatic.NextState);
    }

    [Fact]
    public async Task AutomaticRecoveryDoesNotChangeTheManualRecordingSession()
    {
        await using var f = await Fixture.Open();
        var manual = new RecordingState("Recording", "Synthetic manual session",
            Control: new("Manual", Guid.NewGuid(), "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8))));
        var original = f.Service.State;
        f.Set("_last", manual);
        try
        {
            f.ArmExpiredLease();
            f.AcceptFreshClock(Noon);
            await f.ObserveSchedulerGap();

            f.AssertRecovering();
            Assert.Equal(manual, f.Service.State);
            Assert.Empty(f.Ledger.Document.Entries);
        }
        finally
        {
            // The fixture has no real worker to publish a final state during disposal.
            f.Set("_last", original);
        }
    }

    [Fact]
    public async Task AnEndedLessonIsClaimedOnceAsMissedOnlyAfterRecovery()
    {
        await using var f = await Fixture.Open();
        f.SavePlan(DateOnly.FromDateTime(Noon.Date), new(11, 0), new(11, 40));
        f.ArmExpiredLease();
        f.AcceptFreshClock(Noon);
        await f.ObserveSchedulerGap();
        f.AssertRecovering();
        await f.Command("lease");
        await f.Tick();
        f.AssertRecovering();

        f.AcceptFreshClock(Noon.AddSeconds(1));
        await f.Tick();
        await f.Tick();

        Assert.True(f.Automatic.Enabled, f.Automatic.Message);
        Assert.Equal("Missed", Assert.Single(f.Ledger.Document.Entries).Phase);
        Assert.False(f.Service.State.Active);
    }

    // Feed and plan are private fixtures. All lessons are in the future so that
    // a broken admission check cannot launch a recorder or capture a device.
    private sealed class Fixture : IAsyncDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string _directory = Directory.CreateTempSubdirectory("npedutools-recording-suspend-").FullName;
        private readonly Guid _client = Guid.NewGuid();
        private readonly Guid _connection = Guid.NewGuid();
        private readonly Guid _bridge = Guid.NewGuid();
        private SchoolClockFrame _frame = SchoolClockFrame.Unavailable("Synthetic clock");
        private int _sequence;

        public RecordingService Service { get; }
        public AutomaticRecordingState Automatic => Service.Automatic;
        public RecordingExecutionLedger Ledger => Field<RecordingExecutionLedger>("_ledger");
        public SchoolClockTracker Clock => Field<SchoolClockTracker>("_clock");
        public bool ClassroomPaused { get; set; }
        public bool RemoteExamPaused { get; set; }

        private Fixture()
        {
            Service = new RecordingService("NPEduTools.Test.suspend." + Guid.NewGuid().ToString("N"), _directory, () => _frame,
                () => ClassroomPaused, () => RemoteExamPaused);
        }

        public static async Task<Fixture> Open()
        {
            var fixture = new Fixture();
            fixture.Field<CancellationTokenSource>("_lifetime").Cancel();
            await fixture.Field<Task>("_loop");
            fixture.Set("_bookPath", Path.Combine(fixture._directory, "recording-plans.json"));
            fixture.SavePlan(DateOnly.FromDateTime(Noon.Date));
            return fixture;
        }

        public void SavePlan(DateOnly date, TimeOnly? start = null, TimeOnly? end = null)
        {
            var book = RecordingPlanBook.Create() with
            {
                Recurring = [],
                Dated = [new(Guid.NewGuid(), "下一节", date, start ?? new(13, 0), end ?? new(13, 30))]
            };
            new RecordingPlanBookStore(Field<string>("_bookPath")).Save(book);
        }

        public T Field<T>(string name) => (T)typeof(RecordingService).GetField(name, Private)!.GetValue(Service)!;
        public void Set(string name, object value) => typeof(RecordingService).GetField(name, Private)!.SetValue(Service, value);

        public void ArmExpiredLease() => ArmLease(secondsSinceRenewal: 18);

        public void ArmLease(int secondsSinceRenewal)
        {
            Set("_client", _client);
            Set("_enabled", true);
            long now = Stopwatch.GetTimestamp();
            Set("_enabledAt", now - 60 * Stopwatch.Frequency);
            Set("_appLease", now + (12 - secondsSinceRenewal) * Stopwatch.Frequency);
        }

        public void AcceptFreshClock(DateTimeOffset firstSample)
        {
            var received = Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(500);
            for (var sample = 0; sample < 3; sample++)
            {
                var advance = TimeSpan.FromMilliseconds(250 * sample);
                _frame = new(_connection, _bridge, ++_sequence, 0, firstSample + advance, 0, "Advancing", "Synthetic clock", null);
                Clock.Accept(_frame, received + advance, 0);
            }
        }

        public async Task<long> ObserveSchedulerGap(int seconds = 18, int observedSecondsAgo = 0)
        {
            long observedTick = Stopwatch.GetTimestamp() - observedSecondsAgo * Stopwatch.Frequency;
            long previous = observedTick - seconds * Stopwatch.Frequency;
            var method = typeof(RecordingService).GetMethod("RunTickAsync", Private);
            Assert.NotNull(method);
            await (Task)method.Invoke(Service, [previous, observedTick])!;
            return observedTick;
        }

        public Task Tick() => (Task)typeof(RecordingService).GetMethod("TickAsync", Private)!.Invoke(Service, null)!;

        public Task<HostResponse> Command(string action, Guid? client = null) => Service.HandleAsync(
            new(Protocol.Version, Guid.NewGuid(), "recording.automatic", Automatic: new(action, client ?? _client)));

        public void AssertRecovering()
        {
            Assert.True(Automatic.Enabled, Automatic.Message);
            Assert.Equal("Recovering", Automatic.NextState);
            Assert.Null(Automatic.Next);
            Assert.True(Field<long>("_automaticRecoveryUntil") > Stopwatch.GetTimestamp());
            Assert.Empty(Ledger.Document.Entries);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
