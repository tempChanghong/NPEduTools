using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed class ManualStudyTimingTests
{
    private static readonly DateTimeOffset Now = new(2031, 4, 7, 15, 45, 0, TimeSpan.Zero);

    [Fact]
    public void StartToleranceNeverRevivesAnEndedSession()
    {
        Assert.Null(ManualStudyTiming.Validate(Now, Now.AddSeconds(-5), Now.AddSeconds(1), 600));
        Assert.Contains("开始时间已过", ManualStudyTiming.Validate(Now, Now.AddSeconds(-5).AddTicks(-1), null, null));
        Assert.Contains("结束时间已过", ManualStudyTiming.Validate(Now, Now.AddSeconds(-4), Now.AddSeconds(-1), null));
        Assert.Contains("结束时间已过", ManualStudyTiming.Validate(Now, null, Now, null));
    }

    [Fact]
    public void BookingHorizonAndDurationAreInclusive()
    {
        var last = Now.AddDays(366);
        Assert.Null(ManualStudyTiming.Validate(Now, last, last.AddHours(3), 10800));
        Assert.Contains("366", ManualStudyTiming.Validate(Now, last.AddTicks(1), null, null));
        Assert.Contains("3 小时", ManualStudyTiming.Validate(Now, null, Now.AddHours(3).AddTicks(1), null));
        Assert.Contains("晚于开始", ManualStudyTiming.Validate(Now, last, last, null));
        Assert.NotNull(ManualStudyTiming.Validate(Now, null, null, 10801));
        Assert.NotNull(ManualStudyTiming.Validate(Now, null, null, 0));
        Assert.NotNull(ManualStudyTiming.Validate(DateTimeOffset.MaxValue, null, null, null));
    }
}
