namespace NPEduTools.Core;

public static class RecordingMergeCheck
{
    public static void RequireDuration(double expected, double actual, int fps, int parts)
    {
        // Allow two frames per join and container rounding, never a material fraction of a short clip.
        double tolerance = Math.Min(expected * 0.1, Math.Min(5, Math.Max(1.5, 0.5 + 2.0 * parts / fps)));
        if (fps <= 0 || parts <= 0 || !double.IsFinite(expected) || expected <= 0 ||
            !double.IsFinite(actual) || actual <= 0 || actual < expected - tolerance)
            throw new InvalidDataException("成片长度异常，原片已保留。请在录制记录中核对。");
    }
}
