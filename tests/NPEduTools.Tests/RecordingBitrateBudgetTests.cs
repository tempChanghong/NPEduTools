using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Recorder;

namespace NPEduTools.Tests;

public sealed class RecordingBitrateBudgetTests
{
    [Fact]
    public void OldRecordingOptionsUseOneDecimalGigabytePerHour()
    {
        var options = JsonSerializer.Deserialize<RecordingOptions>(
            """{"display":"Primary","outputDirectory":"C:\\recordings","framesPerSecond":15}""", RecordingContract.Json)!;

        Assert.Null(RecordingContract.Validate(options));
        Assert.Equal(1000, options.MaximumMegabytesPerHour);
        Assert.Equal(15, options.FramesPerSecond);
    }

    [Theory]
    [InlineData(500, 860)]
    [InlineData(1000, 1850)]
    [InlineData(1500, 2840)]
    [InlineData(2000, 3830)]
    public void TheVideoLimitLeavesRoomForAudioAndContainerOverhead(int budget, int expectedVideoKilobits)
    {
        Assert.Equal(expectedVideoKilobits, RecordingBitrateBudget.VideoKilobitsPerSecond(budget));
        Assert.True((expectedVideoKilobits + RecordingBitrateBudget.AudioKilobitsPerSecond) * 1000L * 3600 / 8
            < budget * 1_000_000L);
    }

    [Theory]
    [InlineData(2700, 750_000_000, false)]
    [InlineData(2700, 750_000_001, true)]
    [InlineData(3600, 1_000_000_000, false)]
    [InlineData(5400, 1_500_000_001, true)]
    public void OversizeUsesRecordedDurationAndDecimalMegabytes(int seconds, long bytes, bool expected)
    {
        Assert.Equal(expected, RecordingBitrateBudget.IsExceeded(bytes, seconds, 1000));
    }

    [Theory]
    [InlineData(RecordingContract.SetBitrateBudgetAction, 1000, null)]
    [InlineData(RecordingContract.SetBitrateBudgetAction, 999, "InvalidAutomaticCommand")]
    [InlineData(RecordingContract.SetBitrateBudgetAction, null, "InvalidAutomaticCommand")]
    [InlineData("lease", 1000, "InvalidAutomaticCommand")]
    public void OnlyTheBudgetUpdateCommandCanSendAnAllowedBudget(string action, int? budget, string? expected)
    {
        var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic", 15000,
            Automatic: new(action, Guid.NewGuid(), MaximumMegabytesPerHour: budget));
        Assert.Equal(expected, Protocol.Validate(request));
    }
}
