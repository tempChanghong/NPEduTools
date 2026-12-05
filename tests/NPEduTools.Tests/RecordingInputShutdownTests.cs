using System.Diagnostics;
using NPEduTools.Recorder;

namespace NPEduTools.Tests;

public sealed class RecordingInputShutdownTests
{
    private const string VideoStopped =
        "[in#0/gdigrab @ 00000123abcdef00] Terminating thread with return code 0 (success)";
    private const string AudioStopped =
        "[in#1/f32le @ 00000123abcdef00] Terminating thread with return code 0 (success)";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutCaptureShutdownEvidenceForceStopAtTheTwoSecondBoundary(bool hasAudio)
    {
        var input = new RecordingInputShutdown(hasAudio);

        Assert.False(input.ShouldForceStop(At(10), At(10), At(11.999)));
        Assert.True(input.ShouldForceStop(At(10), At(10), At(12)));
    }

    [Fact]
    public void VideoOnlyCanFinishMuxingAtFourSecondsButMustStopAfterFifteenSeconds()
    {
        var input = new RecordingInputShutdown(hasAudio: false);
        var stopRequestedAt = At(9);
        input.Observe(VideoStopped, At(10.5));

        Assert.False(input.ShouldForceStop(At(10), stopRequestedAt, At(14)));
        Assert.False(input.ShouldForceStop(At(10), stopRequestedAt, At(23.999)));
        Assert.True(input.ShouldForceStop(At(10), stopRequestedAt, At(24)));
    }

    [Theory]
    [InlineData(VideoStopped)]
    [InlineData(AudioStopped)]
    public void AudioCaptureRequiresBothInputThreadsToStop(string inputStopped)
    {
        var input = new RecordingInputShutdown(hasAudio: true);
        input.Observe(inputStopped, At(10.5));

        Assert.True(input.ShouldForceStop(At(10), At(10), At(12)));
    }

    [Theory]
    [InlineData(VideoStopped, AudioStopped)]
    [InlineData(AudioStopped, VideoStopped)]
    public void BothInputAcknowledgmentsCanArriveInEitherOrder(string first, string second)
    {
        var input = new RecordingInputShutdown(hasAudio: true);
        input.Observe(first, At(10.5));
        input.Observe(second, At(11.5));

        Assert.False(input.ShouldForceStop(At(10), At(10), At(14)));
        Assert.True(input.ShouldForceStop(At(10), At(10), At(25)));
    }

    [Theory]
    [InlineData("[q] command received. Exiting.")]
    [InlineData("frame=0")]
    [InlineData("progress=end")]
    [InlineData("[out#0/matroska @ 00000123abcdef00] Terminating thread with return code 0 (success)")]
    [InlineData("[in#1/gdigrab @ 00000123abcdef00] Terminating thread with return code 0 (success)")]
    [InlineData("[in#0/dshow @ 00000123abcdef00] Terminating thread with return code 0 (success)")]
    [InlineData("[in#0/lavfi @ 00000123abcdef00] Terminating thread with return code 0 (success)")]
    [InlineData("[in#0/gdigrab @ not-an-address] Terminating thread with return code 0 (success)")]
    [InlineData("[in#0/gdigrab @ 00000123abcdef00] Terminating thread with return code 1 (failure)")]
    [InlineData("unrelated: " + VideoStopped)]
    [InlineData(VideoStopped + " (unrelated)")]
    [InlineData(AudioStopped)]
    public void NonmatchingLogLinesDoNotExtendTheCaptureWindow(string log)
    {
        var input = new RecordingInputShutdown(hasAudio: false);
        input.Observe(log, At(10.5));

        Assert.True(input.ShouldForceStop(At(10), At(10), At(12)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInputAcknowledgmentAfterTwoSecondsCannotReopenTheWindow(bool hasAudio)
    {
        var input = new RecordingInputShutdown(hasAudio);
        if (hasAudio) input.Observe(AudioStopped, At(10.5));
        input.Observe(VideoStopped, At(12.001));

        Assert.True(input.ShouldForceStop(At(10), At(10), At(14)));
    }

    [Fact]
    public void TheSyntheticInputMarkerIsAcceptedOnlyInAWindowFixture()
    {
        var input = new RecordingInputShutdown(hasAudio: false, allowFixtureInput: true);
        input.Observe("[in#0/lavfi @ 00000123abcdef00] Terminating thread with return code 0 (success)", At(12));

        Assert.False(input.ShouldForceStop(At(10), At(10), At(12)));
    }

    [Fact]
    public void RepeatedAcknowledgmentsNeitherEraseTimelyEvidenceNorExtendTheMuxingDeadline()
    {
        var input = new RecordingInputShutdown(hasAudio: true);
        input.Observe(VideoStopped, At(10.5));
        input.Observe(AudioStopped, At(11.5));
        input.Observe(AudioStopped, At(13));
        input.Observe(VideoStopped, At(13.5));

        Assert.False(input.ShouldForceStop(At(10), At(10), At(14)));
        Assert.True(input.ShouldForceStop(At(10), At(10), At(25)));
    }

    private static long At(double seconds) => (long)(seconds * Stopwatch.Frequency);
}
