namespace NPEduTools.Recorder;

internal static class RecordingBitrateBudget
{
    public const int AudioKilobitsPerSecond = 128;

    // 1 GB/hour allows about 2222 kb/s total. Use 1980 kb/s before audio to
    // leave room for muxing, AAC variation, and a fresh VBV buffer per part.
    public static int VideoKilobitsPerSecond(int maximumMegabytesPerHour)
    {
        int video = maximumMegabytesPerHour * 1980 / 1000 - AudioKilobitsPerSecond;
        return video / 10 * 10;
    }

    public static bool IsExceeded(long bytes, double recordedSeconds, int maximumMegabytesPerHour) =>
        recordedSeconds > 0 && bytes > maximumMegabytesPerHour * 1_000_000d * recordedSeconds / 3600;
}
