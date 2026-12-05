using System.ComponentModel;
using System.Diagnostics;

namespace NPEduTools.Recorder;

internal sealed class RecordingEncoder(Process process, AudioInput? audio, bool allowFixtureInput)
{
    private long _stopRequestedAt;
    private int _forced;

    public Process Process { get; } = process;
    public RecordingInputShutdown Inputs { get; } = new(audio is not null, allowFixtureInput);
    public bool Forced => Volatile.Read(ref _forced) != 0;

    public long RequestStop(long now)
    {
        long existing = Interlocked.CompareExchange(ref _stopRequestedAt, now, 0);
        if (existing != 0) return existing;

        audio?.StopCapture();
        // The control pipe can disappear on natural exit or block during an encoder fault.
        _ = Task.Run(async () =>
        {
            try
            {
                if (Process.HasExited) return;
                using var input = Process.StandardInput;
                await input.WriteLineAsync("q");
                await input.FlushAsync();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception) { }
        });
        return now;
    }

    public void EnforceCutoff(long cutoffAt, long now)
    {
        long requestedAt = RequestStop(now);
        if (Inputs.ShouldForceStop(cutoffAt, requestedAt, now) ||
            (audio is not null && Stopwatch.GetElapsedTime(cutoffAt, now) >= RecordingInputShutdown.CaptureGrace &&
                !audio.StoppedInTime(cutoffAt))) Kill();
    }

    public void Kill()
    {
        try
        {
            if (Process.HasExited) return;
            Process.Kill(entireProcessTree: true);
            Volatile.Write(ref _forced, 1);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }
}
