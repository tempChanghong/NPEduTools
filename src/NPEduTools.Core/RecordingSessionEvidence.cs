using System.Security;
using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.Core;

public readonly record struct RecordingSessionFinding(string? VerifiedOutput, bool HasParts, long VerifiedBytes = 0);

public static class RecordingSessionEvidence
{
    private const string SessionsDirectory = ".npeedutools-sessions";
    private const int MaximumManifestBytes = 1024 * 1024;

    public static string GetAutomaticDirectory(string outputDirectory, Guid sessionId) =>
        Path.Combine(Path.GetFullPath(outputDirectory), SessionsDirectory, $"自动微课-{sessionId:N}");

    public static string? GetExpectedOutput(string directory, Guid sessionId)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        try
        {
            var session = new DirectoryInfo(Path.GetFullPath(directory));
            return session.Parent is { Name: SessionsDirectory, Parent: { } output } &&
                string.Equals(directory, GetAutomaticDirectory(output.FullName, sessionId), PathComparison)
                ? Path.Combine(output.FullName, session.Name + ".mp4") : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static RecordingSessionFinding Inspect(RecordingExecution entry)
    {
        if (entry.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(entry.Key) ||
            entry.RecoveryDirectory is not { } directory || !Path.IsPathFullyQualified(directory))
            return default;

        try
        {
            var session = new DirectoryInfo(Path.GetFullPath(directory));
            if (GetExpectedOutput(directory, entry.SessionId) is not { } output || !IsRegularDirectoryTree(session))
                return default;

            string manifestPath = Path.Combine(session.FullName, "session.json");
            using var file = OpenRegularFile(manifestPath);
            if (file is null) return default;
            long length = file.Length;
            if (length is < 1 or > MaximumManifestBytes) return default;
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) return default;
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });

            var manifest = document.RootElement;
            if (manifest.GetProperty("version").GetInt32() != 1) return default;
            var state = manifest.GetProperty("state");
            var control = state.GetProperty("control");
            if (control.GetProperty("owner").GetString() != "Automatic" ||
                !control.GetProperty("sessionId").TryGetGuid(out var sessionId) || sessionId != entry.SessionId ||
                control.GetProperty("occurrenceId").GetString() != entry.Key)
                return default;

            if (!string.Equals(manifest.GetProperty("output").GetString(), output, PathComparison)) return default;

            var phase = state.GetProperty("phase").GetString();
            if (phase is not ("Starting" or "Recording" or "Pausing" or "Paused" or "Saving" or "Failed" or "Saved" or "Unconfirmed")) return default;
            long verifiedBytes = phase == "Saved" && string.Equals(state.GetProperty("outputFile").GetString(), output, PathComparison) &&
                state.GetProperty("bytes").TryGetInt64(out var savedBytes) && savedBytes > 0 && FileLength(output) == savedBytes
                ? savedBytes : 0;

            var parts = manifest.GetProperty("parts");
            if (parts.GetArrayLength() > 9999) return default;
            var partNames = new HashSet<string>(StringComparer.Ordinal);
            bool hasParts = false;
            foreach (var element in parts.EnumerateArray())
            {
                if (element.GetString() is not { } part || !IsPartName(part) || !partNames.Add(part)) return default;
                if (!hasParts) hasParts = FileLength(Path.Combine(session.FullName, part)) > 0;
            }
            return new(verifiedBytes > 0 ? output : null, hasParts, verifiedBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return default;
        }
    }

    private static bool IsRegularDirectoryTree(DirectoryInfo directory)
    {
        var ancestors = new Stack<DirectoryInfo>();
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
            ancestors.Push(current);
        return ancestors.All(ancestor =>
            (File.GetAttributes(ancestor.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory);
    }

    private static FileStream? OpenRegularFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return null;
            return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static long? FileLength(string path)
    {
        using var file = OpenRegularFile(path);
        return file?.Length;
    }

    private static bool IsPartName(string name) =>
        name.Length == 13 && name.StartsWith("part-", StringComparison.Ordinal) && name.EndsWith(".mkv", StringComparison.Ordinal) &&
        char.IsAsciiDigit(name[5]) && char.IsAsciiDigit(name[6]) && char.IsAsciiDigit(name[7]) && char.IsAsciiDigit(name[8]) &&
        !name.AsSpan(5, 4).SequenceEqual("0000");
}
