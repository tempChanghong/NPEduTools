using System.Runtime.InteropServices;

namespace NPEduTools.Core;

public static class RecordingStorage
{
    public const long MinimumAvailableBytes = 512L * 1024 * 1024;

    public static long? CheckWritableDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        string probe = Path.Combine(directory, ".npedutools-write-test-" + Guid.NewGuid().ToString("N"));
        using (var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            file.WriteByte(0);
            file.Flush(true);
        }

        long? available = ReadAvailableBytes(directory);
        if (available < MinimumAvailableBytes) throw new IOException("保存位置可用空间不足 512 MB。");
        return available;
    }

    public static long? ReadAvailableBytes(string directory, bool queryNetwork = true)
    {
        string fullPath = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows() && IsUnc(fullPath))
            return queryNetwork ? ReadShareAvailableBytes(fullPath) : null;
        return new DriveInfo(Path.GetPathRoot(fullPath)!).AvailableFreeSpace;
    }

    private static bool IsUnc(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal);

    private static long? ReadShareAvailableBytes(string path)
    {
        // A share may accept writes even when a volume query fails.
        // The flushed write remains required. Only the capacity is unknown in that case.
        string directory = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceExW(directory, out ulong available, out _, out _)
            ? (long)Math.Min(available, (ulong)long.MaxValue) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);
}
