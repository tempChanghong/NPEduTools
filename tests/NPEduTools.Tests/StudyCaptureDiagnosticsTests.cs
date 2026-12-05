using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class StudyCaptureDiagnosticsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);
    private static readonly SchoolNoiseWindow Window = new(Start, Start.AddMinutes(90));
    private const string Scope = "synthetic bound classroom";

    private sealed class Clock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public override DateTimeOffset GetUtcNow() => Start.AddHours(-8).AddSeconds(_seconds);
        public void Advance(int seconds) => _seconds += seconds;
    }

    private static StudyHostState Active(Guid session, int seconds = 0) =>
        new("synthetic", "APPLIED", "ACTIVE", "ACTIVE", "Active", "WINDOW_ACTIVE", true,
            Start.AddSeconds(seconds), Window, null, null, new("Schedule", "Active", session, "WINDOW_ACTIVE", true, null, null, true));

    private static StudySessionReport Statistics(Guid id, double seconds) => new(id, true, seconds, 0, (long)(seconds * 10), 0,
        new("dBFS", seconds, -40, -35, 0, 0, 0, [new(0, seconds, -40, -35)]), null, null);

    [Fact]
    public void LateFirstSamplesRetainThePreviousClockBlockWithoutInventingSchoolTime()
    {
        var time = new Clock();
        var events = new List<StudyCaptureEvent>();
        var session = Guid.NewGuid();
        StudyCaptureSample? sample = null;
        var observer = new StudyCaptureDiagnostics(events.Add, () => events, () => sample, time);
        var s = Active(session, 53 * 60);
        observer.Observe(Scope, true, s with
        {
            Phase = "Blocked", Reason = "SCHOOL_CLOCK_UNAVAILABLE", ClockReady = false, SchoolNow = null, Window = null, Execution = null
        });
        Assert.Empty(events);
        time.Advance(1);
        sample = new(session, 0.1);
        observer.Observe(Scope, true, s);

        var cause = Assert.Single(events, e => e.Kind == "BeforeWindowIdentified");
        Assert.Equal("SCHOOL_CLOCK_UNAVAILABLE", cause.Reason);
        Assert.Null(cause.SchoolTime);
        Assert.Equal(s.SchoolNow, Assert.Single(events, e => e.Kind == "FirstSamples").SchoolTime);
        Assert.Contains(observer.Describe(Scope, "Daily", Window), note => note.Contains("19:53:00"));
        Assert.Contains(observer.Describe(Scope, "Daily", Window), note => note.Contains("识别到本时段前") && note.Contains("学校时间未确认"));
    }

    [Fact]
    public void OfflineSampleGrowthDoesNotInventAnInterruptionAndRealGapsEndOnProgress()
    {
        var time = new Clock();
        var events = new List<StudyCaptureEvent>();
        var session = Guid.NewGuid();
        var sample = new StudyCaptureSample(session, 1);
        var observer = new StudyCaptureDiagnostics(events.Add, () => events, () => sample, time);
        var s = Active(session);
        observer.Observe(Scope, true, s);
        var offline = s with { Reason = "OFFLINE_CONTINUING", Execution = s.Execution! with { SignalFresh = false } };
        for (int i = 1; i <= 7; i++)
        {
            time.Advance(1);
            sample = sample with { SampledSeconds = sample.SampledSeconds + 1 };
            observer.Observe(Scope, true, offline with { SchoolNow = Start.AddSeconds(i) });
        }
        Assert.DoesNotContain(events, e => e.Kind == "SamplingInterrupted");

        time.Advance(4);
        observer.Observe(Scope, true, offline with { SchoolNow = Start.AddSeconds(11) });
        Assert.DoesNotContain(events, e => e.Kind == "SamplingInterrupted");
        time.Advance(1);
        observer.Observe(Scope, true, offline with { SchoolNow = Start.AddSeconds(12) });
        Assert.Single(events, e => e.Kind == "SamplingInterrupted");
        time.Advance(1);
        sample = sample with { SampledSeconds = sample.SampledSeconds + 1 };
        observer.Observe(Scope, true, offline with { SchoolNow = Start.AddSeconds(13) });

        Assert.Single(events, e => e.Kind == "SamplingResumed");
        Assert.Contains(observer.Describe(Scope, "Daily", Window), note => note.Contains("19:00:12") && note.Contains("19:00:13"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartReportsTheLast37MinutesAndOnlyIdentifiesEarlierConfirmedSamples(bool priorCapture)
    {
        var time = new Clock();
        var dir = Directory.CreateTempSubdirectory("np-study-gap-");
        string file = Path.Combine(dir.FullName, StudyCaptureJournal.FileName);
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        try
        {
            await using (var journal = new StudyCaptureJournal(dir.FullName, time))
            {
                var prior = new StudyCaptureDiagnostics(journal.Record, () => journal.Recent,
                    () => new(first, priorCapture ? 1 : 0), time);
                prior.Observe(Scope, true, Active(first));
            }
            time.Advance(53 * 60);
            await using var secondJournal = new StudyCaptureJournal(dir.FullName, time);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (secondJournal.Recent.Count == 0) await Task.Delay(10, timeout.Token);

            double seconds = 0.1;
            var s = Active(last, 53 * 60);
            var diagnostics = new StudyCaptureDiagnostics(secondJournal.Record, () => secondJournal.Recent, () => new(last, seconds), time);
            await using var reports = new StudyReportService(() => (Scope, true, s),
                () => Statistics(last, seconds) with { Complete = s.Phase == "Outside" }, time, false)
            { CaptureDiagnostics = diagnostics };
            reports.Snapshot();
            seconds = 37 * 60;
            time.Advance(37 * 60 - 1);
            s = Active(last, 90 * 60 - 1);
            reports.Snapshot();
            time.Advance(6);
            s = s with { Phase = "Outside", Reason = "OUTSIDE_WINDOW", SchoolNow = Window.End.AddSeconds(5), Window = null, Execution = null };
            var data = reports.Snapshot().Data!;

            Assert.Equal(37 * 60, data.SampledSeconds);
            Assert.Equal(90 * 60, data.ExpectedSeconds);
            Assert.Equal(priorCapture, data.Notes.Any(note => note.Contains("更早的后台实例")));
            Assert.Contains(data.Notes, note => note.Contains("19:53:00"));
            Assert.Empty(diagnostics.Describe("another classroom", "Daily", Window));
            Assert.Empty(diagnostics.Describe(Scope, "Exam", Window));
            Assert.Empty(diagnostics.Describe(Scope, "Daily", Window with { Start = Start.AddMinutes(1) }));
        }
        finally { File.Delete(file); dir.Delete(); }
    }
}
