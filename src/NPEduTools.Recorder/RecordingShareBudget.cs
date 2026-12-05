namespace NPEduTools.Recorder;

internal static class RecordingShareBudget
{
    public const long LimitBytes = 500_000_000;
    private const long FirstTargetBytes = 475_000_000;
    private const long RetryTargetBytes = 485_000_000;

    public static int VideoKilobits(double duration, long audioBytes)
    {
        if (!double.IsFinite(duration) || duration <= 0 || audioBytes is < 0 or >= FirstTargetBytes)
            throw new InvalidDataException("无法在保留原音频的情况下导出 500 MB 副本。");
        // The remaining 25 MB leaves room for MP4 metadata and encoder overshoot.
        return ToKilobits((FirstTargetBytes - audioBytes) * 8 / (duration * 1000));
    }

    public static int RetryVideoKilobits(int previous, long actualBytes, long audioBytes)
    {
        if (previous <= 1 || actualBytes <= LimitBytes || audioBytes is < 0 or >= RetryTargetBytes)
            throw new InvalidDataException("无法在保留原音频的情况下导出 500 MB 副本。");
        // Estimate the observed video allocation after subtracting the audio we copy verbatim.
        return ToKilobits(Math.Min(previous - 1, previous * ((double)(RetryTargetBytes - audioBytes) / (actualBytes - audioBytes))));
    }

    private static int ToKilobits(double value)
    {
        if (value < 1 || value > int.MaxValue)
            throw new InvalidDataException("无法在保留原音频的情况下导出 500 MB 副本。");
        return (int)Math.Floor(value);
    }
}
