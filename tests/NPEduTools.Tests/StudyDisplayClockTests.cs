using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed class StudyDisplayClockTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Do not read Windows wall time");
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 24, 23, 59, 58, TimeSpan.Zero);
    private static readonly StudyClockSample Sample = new(Guid.NewGuid(), Guid.NewGuid(), 1, 1, 0);
    private static StudyHostState State(long ms, long sequence = 1, double age = 0) =>
        new("v1", "APPLIED", "READY", "ACTIVE", "Active", "WINDOW_ACTIVE", true, Start.AddMilliseconds(ms),
            new(Start, Start.AddHours(1)), null, null, ClockSample: Sample with { AgeMs = age, Sequence = sequence });

    [Fact]
    public void Ten_minutes_of_unsynchronized_reads_track_each_second_without_repeating_or_skipping()
    {
        var time = new Clock();
        var display = new StudyDisplayClock(time);
        long previous = -1, lastTick = 0, nextRead = 0;
        var random = new Random(14);
        for (; time.Ms <= 600_000; time.Ms++)
        {
            if (time.Ms == nextRead)
            {
                int halfTrip = random.Next(0, 45);
                long sampled = (time.Ms - halfTrip) / 510 * 510 / 250 * 250;
                if (time.Ms == 0) halfTrip = 0;
                display.Apply(State(sampled, sampled + 1, time.Ms - halfTrip - sampled), TimeSpan.FromMilliseconds(2 * halfTrip));
                nextRead += random.Next(510, 620);
            }
            var now = display.Read().Now!.Value;
            long second = (now - Start).Ticks / TimeSpan.TicksPerSecond;
            if (second == previous) continue;
            Assert.Equal(previous + 1, second);
            if (previous >= 0) Assert.InRange(time.Ms - lastTick, 999, 1001);
            previous = second;
            lastTick = time.Ms;
        }
        Assert.Equal(600, previous);
    }

    [Theory]
    [InlineData(-200)]
    [InlineData(200)]
    [InlineData(520)]
    [InlineData(-520)]
    public void Small_offsets_slew_monotonically_without_stepping(int error)
    {
        var time = new Clock();
        var display = new StudyDisplayClock(time);
        display.Apply(State(0), default);
        DateTimeOffset previous = Start;
        for (int i = 1; i <= 32; i++)
        {
            time.Ms += 500;
            var before = display.Read().Now!.Value;
            display.Apply(State(time.Ms + error, i + 1), default);
            var now = display.Read().Now!.Value;
            Assert.Equal(before, now);
            Assert.InRange((now - previous).TotalMilliseconds, 459, 541);
            previous = now;
        }
        Assert.InRange(Math.Abs((previous - Start).TotalMilliseconds - time.Ms - error), 0, 40);
    }

    [Fact]
    public void Cached_replayed_and_frozen_samples_never_extend_the_original_deadline()
    {
        var time = new Clock();
        var display = new StudyDisplayClock(time);
        var initial = State(400, 7, 500);
        display.Apply(initial, TimeSpan.FromMilliseconds(200));
        Assert.Equal(Start.AddSeconds(1), display.Read().Now);
        time.Ms = 400;
        display.Apply(initial, TimeSpan.FromMilliseconds(600));
        display.Apply(State(800, 6), default);
        display.Apply(State(400, 8), default);
        display.Apply(State(410, 9, 1490), TimeSpan.FromMilliseconds(60));
        display.Apply(initial, default);
        Assert.Equal(Start.AddMilliseconds(1400), display.Read().Now);
        time.Ms = 800;
        display.Apply(State(400, 9), default);
        Assert.Null(display.Read().Now);
        display.Apply(State(1500, 10, 1450), TimeSpan.FromMilliseconds(50));
        Assert.Null(display.Read().Now);
        display.Apply(State(2000, 11), default);
        Assert.Equal(Start.AddSeconds(2), display.Read().Now);
        display.Apply(State(2000, 11) with { ClockReady = false }, default);
        Assert.Null(display.Read().Now);
    }

    [Fact]
    public void Real_corrections_new_epoch_legacy_and_source_changes_reanchor_immediately()
    {
        var time = new Clock();
        var display = new StudyDisplayClock(time);
        display.Apply(State(0), default);
        time.Ms = 300;
        display.Apply(State(1300, 2), default);
        Assert.Equal(Start.AddMilliseconds(1300), display.Read().Now);
        display.Apply(State(-2000, 3), default);
        Assert.Equal(Start.AddSeconds(-2), display.Read().Now);
        display.Apply(State(-1700) with { ClockSample = Sample with { Epoch = 2 } }, default);
        Assert.Equal(Start.AddMilliseconds(-1700), display.Read().Now);
        display.Apply(State(0) with { ClockSample = null }, default);
        time.Ms += 500;
        Assert.Equal(Start, display.Read().Now);
        Assert.Null(display.Read().NextTick);
        time.Ms += 1000;
        display.Apply(State(0) with { ClockSample = null }, default);
        Assert.Null(display.Read().Now);
        var exam = State(250) with { Mode = "Exam", ClockSource = "Windows", ClockSample = null };
        display.Apply(exam, default);
        Assert.Equal(TimeSpan.FromMilliseconds(750), display.Read().NextTick);
        time.Ms += 1100;
        display.Apply(exam, default);
        Assert.Equal(Start.AddMilliseconds(1350), display.Read().Now);
        time.Ms += 400;
        Assert.Null(display.Read().Now);
        display.Reset();
        Assert.Null(display.Read().NextTick);
    }
}
