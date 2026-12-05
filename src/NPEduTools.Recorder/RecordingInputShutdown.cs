using System.Diagnostics;

namespace NPEduTools.Recorder;

internal sealed class RecordingInputShutdown(bool hasAudio, bool allowFixtureInput = false)
{
    public static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FinalizationGrace = TimeSpan.FromSeconds(15);
    private long _videoStoppedAt, _audioStoppedAt;

    public void Observe(string line, long now)
    {
        // FFmpeg reports this from the demux task wrapper after the read loop
        // has returned. Receipt of q and progress=end do not establish this.
        if (Matches(line, "[in#0/gdigrab @ ") || (allowFixtureInput && Matches(line, "[in#0/lavfi @ ")))
            Interlocked.CompareExchange(ref _videoStoppedAt, now, 0);
        else if (hasAudio && Matches(line, "[in#1/f32le @ "))
            Interlocked.CompareExchange(ref _audioStoppedAt, now, 0);
    }

    public bool ShouldForceStop(long cutoffAt, long stopRequestedAt, long now) =>
        Stopwatch.GetElapsedTime(stopRequestedAt, now) >= FinalizationGrace ||
        (Stopwatch.GetElapsedTime(cutoffAt, now) >= CaptureGrace &&
            (!StoppedInTime(Volatile.Read(ref _videoStoppedAt), cutoffAt) ||
             (hasAudio && !StoppedInTime(Volatile.Read(ref _audioStoppedAt), cutoffAt))));

    internal static bool StoppedInTime(long stoppedAt, long cutoffAt) =>
        stoppedAt != 0 && Stopwatch.GetElapsedTime(cutoffAt, stoppedAt) <= CaptureGrace;

    private static bool Matches(ReadOnlySpan<char> line, ReadOnlySpan<char> prefix)
    {
        const string suffix = "] Terminating thread with return code 0 (success)";
        if (line.Length <= prefix.Length + suffix.Length ||
            !line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(suffix, StringComparison.Ordinal)) return false;
        foreach (char digit in line[prefix.Length..^suffix.Length])
            if (!char.IsAsciiHexDigit(digit)) return false;
        return true;
    }
}
