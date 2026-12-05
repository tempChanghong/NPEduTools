using NPEduTools.Recorder;

namespace NPEduTools.Tests;

public sealed class RecordingShareBudgetTests
{
    [Fact]
    public void TheShareLimitIs500DecimalMegabytes()
    {
        Assert.Equal(500_000_000L, RecordingShareBudget.LimitBytes);
    }

    [Theory]
    [InlineData(2700, 43_200_000L, 1279)]
    [InlineData(2700, 0L, 1407)]
    [InlineData(3600, 57_600_000L, 927)]
    [InlineData(1, 474_999_875L, 1)]
    public void CopiesAudioWithinAnExplicitTotalBudgetAndRoundsVideoDown(double seconds, long audioBytes, int expected)
    {
        Assert.Equal(expected, RecordingShareBudget.VideoKilobits(seconds, audioBytes));
    }

    [Theory]
    [InlineData(double.NaN, 0L)]
    [InlineData(double.PositiveInfinity, 0L)]
    [InlineData(0, 0L)]
    [InlineData(-10, 0L)]
    [InlineData(2700, -1L)]
    [InlineData(2700, 475_000_000L)]
    [InlineData(1, 474_999_876L)]
    [InlineData(2700, long.MaxValue)]
    public void RefusesAMissingDurationOrInsufficientVideoBudget(double seconds, long audioBytes)
    {
        Assert.Throws<InvalidDataException>(() => RecordingShareBudget.VideoKilobits(seconds, audioBytes));
    }

    [Theory]
    [InlineData(0L, 1200)]
    [InlineData(40_000_000L, 1192)]
    public void AnOversizeRetryReservesThreePercentAfterAllowingForCopiedAudio(long audioBytes, int expected)
    {
        const int firstVideoBudget = 1300;
        const long firstBytes = 525_000_000;

        Assert.Equal(expected, RecordingShareBudget.RetryVideoKilobits(firstVideoBudget, firstBytes, audioBytes));
    }

    [Theory]
    [InlineData(0, 525_000_000L, 40_000_000L)]
    [InlineData(1300, 0L, 0L)]
    [InlineData(1300, 500_000_000L, 0L)]
    [InlineData(1300, 525_000_000L, -1L)]
    [InlineData(1300, 525_000_000L, 485_000_000L)]
    [InlineData(1300, 525_000_000L, 525_000_000L)]
    [InlineData(1, 525_000_000L, 0L)]
    public void RefusesAnOversizeRetryWhenThereIsNoLowerValidVideoBudget(int previousKbps, long actualBytes, long audioBytes)
    {
        Assert.Throws<InvalidDataException>(() => RecordingShareBudget.RetryVideoKilobits(previousKbps, actualBytes, audioBytes));
    }
}
