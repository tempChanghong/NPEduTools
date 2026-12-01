using System.Diagnostics;
using System.Reflection;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class RecordingUpcomingTests
{
    [Theory]
    [InlineData("unchanged")]
    [InlineData("plan-replaced")]
    [InlineData("same-slot-new-subject")]
    [InlineData("already-started")]
    [InlineData("already-recording")]
    [InlineData("profile-changed")]
    [InlineData("date-changed")]
    [InlineData("lease-ended")]
    public async Task SkipUpcomingOnlyPersistsTheShownFutureOccurrence(string change)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.upcoming." + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Path.GetTempPath(), pipe);
        var frame = SchoolClockFrame.Unavailable("isolated fixture");
        var service = new RecordingService(pipe, directory, () => frame);
        T Field<T>(string name) => (T)typeof(RecordingService).GetField(name, flags)!.GetValue(service)!;
        void Set(string name, object value) => typeof(RecordingService).GetField(name, flags)!.SetValue(service, value);
        string path = Field<string>("_bookPath");
        // Deterministic command-only fixture: no worker is created and the background loop is stopped.
        Field<CancellationTokenSource>("_lifetime").Cancel();
        await Field<Task>("_loop");
        try
        {
            var date = new DateOnly(2031, 4, 7);
            var book = RecordingPlanBook.Create() with { Recurring = [], Dated =
                [new(Guid.NewGuid(), "当前课", date, new(12, 0), new(12, 30)), new(Guid.NewGuid(), "下一课", date, new(12, 35), new(13, 0)),
                 new(Guid.NewGuid(), "后续课", date, new(13, 10), new(13, 40))] };
            new RecordingPlanBookStore(path).Save(book);
            var plans = CalendarRecordingPlanner.Build(book, date, null);
            var ledger = Field<RecordingExecutionLedger>("_ledger");
            var current = ledger.Add(Guid.Empty, date, plans[0], "Recording", "synthetic active session");
            var state = new RecordingState("Recording", "synthetic active session", Control: new("Automatic", current.SessionId, current.Key, 0, 0));
            Set("_last", state);
            var clock = Field<SchoolClockTracker>("_clock");
            Guid client = Guid.NewGuid();
            Set("_enabled", true); Set("_client", client); Set("_appLease", long.MaxValue);
            void SetFresh(DateOnly today, TimeOnly time, Guid profile = default)
            {
                Guid connection = Guid.NewGuid(), bridge = Guid.NewGuid();
                var at = Stopwatch.GetElapsedTime(0);
                var now = new DateTimeOffset(today.ToDateTime(time), TimeSpan.Zero);
                var source = profile == Guid.Empty ? null : new DaySchedule(profile, profile, profile, "隔离课表",
                    today, "fixture", now, true, true, "隔离学校时间", []);
                for (int i = 0; i < 3; i++)
                {
                    frame = new(connection, bridge, i + 1, 0, now.AddSeconds(i * .5), 0, "Advancing", "fixture", source);
                    clock.Accept(frame, at - TimeSpan.FromSeconds(1 - i * .5), 0);
                }
                clock.ConfirmDate();
                Assert.True(clock.Read(Stopwatch.GetElapsedTime(0)).CanStart);
            }

            SetFresh(date, new(12, 15));
            var snapshotType = typeof(RecordingService).GetNestedType("UpcomingSnapshot", BindingFlags.NonPublic)!;
            Set("_upcoming", Activator.CreateInstance(snapshotType, [plans[1], Guid.Empty, "Ready"])!);
            var shown = service.Automatic.Next!;
            Assert.Equal("下一课", shown.Subject);
            Assert.True(RecordingContract.IsUpcomingTarget(shown.SkipTarget));
            string? refreshed = "下一课";
            string errorCode = "RECORDING_UPCOMING_CHANGED";
            switch (change)
            {
                case "plan-replaced":
                    new RecordingPlanBookStore(path).Save(book with { Dated = [book.Dated[0], book.Dated[2]] });
                    refreshed = "后续课";
                    break;
                case "same-slot-new-subject":
                    new RecordingPlanBookStore(path).Save(book with { Dated = [book.Dated[0], book.Dated[1] with { Name = "代课" }, book.Dated[2]] });
                    refreshed = "代课";
                    break;
                case "already-started":
                case "already-recording":
                    if (change == "already-recording")
                    {
                        ledger.Update(current.SessionId, "Recorded");
                        var active = ledger.Add(Guid.Empty, date, plans[1], "Recording", "synthetic next session");
                        state = new("Recording", "synthetic next session", Control: new("Automatic", active.SessionId, active.Key, 0, 0));
                        Set("_activePlan", plans[1]);
                    }
                    SetFresh(date, new(12, 40)); refreshed = "后续课"; errorCode = "RECORDING_UPCOMING_STARTED"; break;
                case "profile-changed":
                    SetFresh(date, new(12, 15), Guid.NewGuid()); break;
                case "date-changed":
                    var tomorrow = date.AddDays(1);
                    new RecordingPlanBookStore(path).Save(book with { Dated = book.Dated.Select(d => d with { Date = tomorrow }).ToArray() });
                    SetFresh(tomorrow, new(12, 15)); break;
                case "lease-ended":
                    Set("_appLease", 0L); refreshed = null; break;
            }
            var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic",
                Automatic: new(RecordingContract.SkipPlannedUpcoming, client, ExpectedOccurrence: shown.SkipTarget));
            Assert.Null(Protocol.Validate(request));
            Assert.NotNull(Protocol.Validate(request with { Automatic = request.Automatic! with { Options = new("fixture", directory) } }));
            Assert.NotNull(Protocol.Validate(request with { Automatic = request.Automatic! with { ExpectedOccurrence = null } }));
            Assert.NotNull(Protocol.Validate(request with { Automatic = request.Automatic! with { ExpectedOccurrence = new string('X', 64) } }));
            Assert.NotNull(Protocol.Validate(request with { Automatic = request.Automatic! with { Action = "skip-upcoming" } }));
            foreach (string oldAction in new[] { "skip-upcoming", "skip-next" })
            {
                if (oldAction == "skip-next") Set("_last", new RecordingState("Idle", "no current session"));
                var legacy = request with { Automatic = new(oldAction, client) };
                Assert.Null(Protocol.Validate(legacy));
                var refused = await service.HandleAsync(legacy);
                Assert.Equal("RECORDING_UPCOMING_TARGET_REQUIRED", refused.ErrorCode);
                Assert.DoesNotContain(ledger.Document.Entries, e => e.Phase == "Skipped");
            }
            Set("_last", state);
            var response = await service.HandleAsync(request);
            Assert.Equal(state, service.State);
            if (change != "unchanged")
            {
                Assert.Equal("Rejected", response.Outcome);
                Assert.Equal(errorCode, response.ErrorCode);
                if (change == "already-recording") Assert.StartsWith("已开录", response.Message);
                if (change == "already-started") Assert.StartsWith("已到录制时段", response.Message);
                Assert.Equal(refreshed, response.Automatic!.Next?.Subject);
                Assert.DoesNotContain(ledger.Document.Entries, e => e.Phase == "Skipped");
                return;
            }
            Assert.Equal("Succeeded", response.Outcome);
            Assert.Equal("已跳过", response.Message);
            Assert.Equal("后续课", response.Automatic!.Next?.Subject);
            var retry = await service.HandleAsync(request);
            Assert.Equal("Succeeded", retry.Outcome);
            Assert.Equal("已跳过", retry.Message);
            new RecordingPlanBookStore(path).Save(book with { Dated = [book.Dated[0], book.Dated[2]] });
            Assert.Equal("已跳过", (await service.HandleAsync(request with { RequestId = Guid.NewGuid() })).Message);
            SetFresh(date, new(12, 15), Guid.NewGuid());
            Assert.Equal("RECORDING_UPCOMING_CHANGED", (await service.HandleAsync(request)).ErrorCode);
            Assert.Equal(state, service.State);
            Assert.Equal("Recording", ledger.Document.Entries.Single(e => e.Subject == "当前课").Phase);
            Assert.Equal("下一课", Assert.Single(ledger.Document.Entries, e => e.Phase == "Skipped").Subject);
            var reopened = new RecordingExecutionLedger(Path.Combine(directory, "recording-executions.json")); reopened.Load();
            var skipped = reopened.Document.Entries.Single(e => e.Subject == "下一课");
            Assert.Equal("Skipped", skipped.Phase);
            Assert.Equal(new RecordingSkipReceipt(shown.SkipTarget!, Guid.Empty), skipped.SkipReceipt);
        }
        finally
        {
            Set("_last", new RecordingState("Idle", "fixture finished"));
            await service.DisposeAsync();
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
    [Fact]
    public async Task HostUpcomingIsReadOnlyAndInvalidatedByClockSkipModeAndDisable()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        bool paused = false;
        string pipe = "NPEduTools.Test.home-upcoming." + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Path.GetTempPath(), pipe);
        var service = new RecordingService(pipe, directory, () => SchoolClockFrame.Unavailable("isolated"), () => paused);
        T Field<T>(string name) => (T)typeof(RecordingService).GetField(name, flags)!.GetValue(service)!;
        void Set(string name, object value) => typeof(RecordingService).GetField(name, flags)!.SetValue(service, value);
        Field<CancellationTokenSource>("_lifetime").Cancel(); await Field<Task>("_loop");
        try
        {
            var date = new DateOnly(2031, 4, 7);
            var book = RecordingPlanBook.Create() with { Recurring = [], Dated = [new(Guid.NewGuid(), "数学", date, new(12, 35), new(13, 0))] };
            var plan = Assert.Single(CalendarRecordingPlanner.Build(book, date, null));
            var snapshotType = typeof(RecordingService).GetNestedType("UpcomingSnapshot", BindingFlags.NonPublic)!;
            Set("_upcoming", Activator.CreateInstance(snapshotType, [plan, Guid.Empty, "Ready"])!);
            Set("_enabled", true);
            Set("_appLease", long.MaxValue);
            var clock = Field<SchoolClockTracker>("_clock");
            Guid connection = Guid.NewGuid(), bridge = Guid.NewGuid();
            void Fresh()
            {
                var at = Stopwatch.GetElapsedTime(0);
                var now = new DateTimeOffset(date.ToDateTime(new(12, 15)), TimeSpan.Zero);
                for (int i = 0; i < 3; i++) clock.Accept(new(connection, bridge, i + 1, 0, now.AddSeconds(i * .5), 0, "Advancing", "fixture"), at - TimeSpan.FromSeconds(1 - i * .5), 0);
            }
            Fresh();
            Assert.Equal("Ready", service.Automatic.NextState);
            Assert.Equal("数学", service.Automatic.Next!.Subject);
            Assert.Equal(plan.Start, service.Automatic.Next.Start);
            Assert.False(File.Exists(Path.Combine(directory, "recording-executions.json")));
            Set("_runtimeReserved", 1); Assert.Null(service.Automatic.Next); Set("_runtimeReserved", 0);
            paused = true; Assert.Equal("Suspended", service.Automatic.NextState); Assert.Null(service.Automatic.Next); paused = false;
            var ledger = Field<RecordingExecutionLedger>("_ledger");
            ledger.SkipDate(date); Assert.Equal("SkippedToday", service.Automatic.NextState); Assert.Null(service.Automatic.Next); ledger.SkipDate(null);
            ledger.Add(Guid.Empty, date, plan, "Skipped", "fixture"); Assert.Null(service.Automatic.Next); Assert.Equal("Pending", service.Automatic.NextState);
            clock.Unavailable("fixture disconnected", Stopwatch.GetElapsedTime(0));
            Assert.Equal("ClockPending", service.Automatic.NextState); Assert.Null(service.Automatic.Next);
            Set("_enabled", false); Assert.Equal("Disabled", service.Automatic.NextState); Assert.Null(service.Automatic.Next);
        }
        finally { await service.DisposeAsync(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
