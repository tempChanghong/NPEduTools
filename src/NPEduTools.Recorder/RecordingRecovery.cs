using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using NPEduTools.Contracts;

namespace NPEduTools.Recorder;

internal static partial class RecordingRecovery
{
    internal sealed record Result(string OutputFile, bool IsPartial, string[] SkippedParts);
    internal sealed class Failure(string code, string message, List<string>? parts = null) : IOException(message)
    {
        public RecordingRecoveryFailure Receipt { get; } = new(1, code, parts?.Count ?? 0,
            parts?.Take(RecordingRecoveryFailure.PreviewLimit).ToArray() ?? []);
    }

    public static async Task<Result> RecoverAsync(string directory, bool onlyUsableParts = false)
    {
        directory = Path.GetFullPath(directory);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("请选择实际的片段目录。");
        string manifest = Path.Combine(directory, "session.json");
        if (new FileInfo(manifest).Length > 1024 * 1024) throw new InvalidDataException("片段清单过大。");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(manifest));
        var root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("不支持的片段清单版本。");
        int width = root.GetProperty("width").GetInt32(), height = root.GetProperty("height").GetInt32();
        if (width is < 2 or > 1920 || height is < 2 or > 1080) throw new InvalidDataException("片段尺寸无效。");
        var options = root.GetProperty("options").Deserialize<RecordingOptions>(RecordingContract.Json)!;
        var parts = root.GetProperty("parts").EnumerateArray().Select(p => p.GetString() ?? "").ToArray();
        if (parts.Length is < 1 or > 9999 || parts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parts.Length ||
            parts.Any(part => !PartName().IsMatch(part)))
            throw new InvalidDataException("片段清单为空、包含重复项或名称无效。");
        if (!File.Exists(MediaTools.Tool("ffmpeg")) || !File.Exists(MediaTools.Tool("ffprobe")))
            throw new Failure("MissingTools", "录制组件缺失，请使用包含 FFmpeg 的完整程序包。");

        bool audio = options.SystemAudio || options.Microphone;
        var watch = Stopwatch.StartNew();
        var verified = new List<string>();
        var skipped = new List<string>();
        long bytes = 0;
        foreach (var part in parts)
        {
            var file = new FileInfo(Path.Combine(directory, part));
            try
            {
                if (!file.Exists || file.Length == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("片段不存在、为空或是链接：" + part);
                await MediaTools.VerifyRecoveryFragmentAsync(file.FullName, audio, width, height, RemainingValidation(watch));
                bytes = checked(bytes + file.Length);
                verified.Add(part);
            }
            catch (Exception error) when (onlyUsableParts && error is (IOException or UnauthorizedAccessException or JsonException or InvalidDataException))
            {
                skipped.Add(part);
            }
        }
        if (verified.Count == 0)
            throw new Failure("NoUsableParts", $"清单中的片段均不可恢复，共 {skipped.Count} 段。", skipped);
        if (MediaTools.FreeSpace(directory) < checked(bytes + 64L * 1024 * 1024))
            throw new Failure("LowSpace", "剩余空间不足，请释放空间后恢复。");
        bool isPartial = skipped.Count != 0;
        string name = (isPartial ? "部分恢复-" : "恢复-") + Guid.NewGuid().ToString("N");
        string list = Path.Combine(directory, name + ".txt");
        string temporary = Path.Combine(directory, name + ".partial.mp4"), output = Path.Combine(directory, name + ".mp4");
        try
        {
            await File.WriteAllLinesAsync(list, verified.Select(p => $"file '{p}'"));
            await MediaTools.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-xerror", "-n", "-f", "concat", "-safe", "1", "-i", list,
                "-map", "0", "-c", "copy", "-movflags", "+faststart", temporary], directory, TimeSpan.FromMinutes(2));
            await MediaTools.VerifyAsync(temporary, audio, width, height);
            // Verify the combined file as well as its individual inputs.
            await MediaTools.DecodeRecoveryMediaAsync(temporary, audio, fragment: false, TimeSpan.FromMinutes(10));
            File.Move(temporary, output);
            return new(output, isPartial, skipped.ToArray());
        }
        finally
        {
            DeleteScratchFile(list);
            DeleteScratchFile(temporary);
        }
    }

    private static TimeSpan RemainingValidation(Stopwatch watch)
    {
        var remaining = TimeSpan.FromMinutes(10) - watch.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException("校验片段超时，请核对保存位置后重试。");
    }

    private static void DeleteScratchFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"\Apart-[0-9]{4}\.mkv\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartName();
}
