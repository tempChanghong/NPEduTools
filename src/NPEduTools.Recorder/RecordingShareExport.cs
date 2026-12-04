using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.Recorder;

internal static class RecordingShareExport
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MediaTimeout = TimeSpan.FromHours(6);

    private sealed record Status(string Phase, double? Fraction = null, string? OutputFile = null, long Bytes = 0, string? Error = null);
    private sealed record StreamTiming(double Start, double Duration);
    private sealed record Audio(StreamTiming Timing, int Channels, int SampleRate);
    private sealed record Media(double Duration, int Width, int Height, double FrameRate, long Frames, StreamTiming Video, Audio[] Audio);

    public static async Task<int> RunAsync(string path)
    {
        using var self = Process.GetCurrentProcess();
        MediaTools.PreferBackgroundPriority(self);
        using var canceled = new CancellationTokenSource();
        if (Console.IsInputRedirected) _ = Task.Run(() => WatchOwnerAsync(canceled.Token, canceled));
        try
        {
            var (output, bytes) = await ExportAsync(path, canceled.Token);
            Publish(new("Saved", OutputFile: output, Bytes: bytes));
            return 0;
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
            Publish(new("Canceled"));
            return 5;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                                      NotSupportedException or JsonException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            if (canceled.IsCancellationRequested)
            {
                Publish(new("Canceled"));
                return 5;
            }
            string message = error switch
            {
                InvalidDataException => error.Message,
                UnauthorizedAccessException => "无法读取原片或在同一文件夹保存副本，请检查访问权限。",
                FileNotFoundException => "找不到原片或媒体组件，请检查录制文件和安装包。",
                TimeoutException => "媒体处理超时，请稍后重试。",
                _ => "请检查原片能否播放、保存位置是否有足够空间，再重试。"
            };
            try { Console.Error.WriteLine(error.Message); }
            catch (IOException) { }
            Publish(new("Failed", Error: message));
            return 4;
        }
    }

    private static async Task WatchOwnerAsync(CancellationToken stopping, CancellationTokenSource canceled)
    {
        try
        {
            while (await Console.In.ReadLineAsync(stopping) is { } line && !string.Equals(line, "cancel", StringComparison.Ordinal)) { }
            canceled.Cancel();
        }
        catch (IOException)
        {
            try { canceled.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
    }

    private static void Publish(Status status)
    {
        try { Console.WriteLine(JsonSerializer.Serialize(status, RecordingContract.Json)); }
        catch (IOException) { }
    }

    private static async Task<(string File, long Bytes)> ExportAsync(string path, CancellationToken cancellation)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择录制历史里的原始 MP4 文件。");
        if (!File.Exists(MediaTools.Tool("ffmpeg")) || !File.Exists(MediaTools.Tool("ffprobe")))
            throw new InvalidDataException("缺少录制媒体组件，请使用完整安装包后重试。");

        path = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(path)!;
        Publish(new("Inspecting"));
        cancellation.ThrowIfCancellationRequested();
        await using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        Media input = await InspectAsync(path, directory, cancellation);
        string scratch = Path.Combine(directory, $".npedutools-share-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        try
        {
            string temporary = Path.Combine(scratch, "output.mp4");
            if (original.Length <= RecordingShareBudget.LimitBytes)
            {
                Publish(new("Copying"));
                await using var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                await original.CopyToAsync(target, cancellation);
            }
            else
            {
                var audio = await ReadAudioPacketsAsync(path, input, scratch, cancellation);
                int videoKilobits = RecordingShareBudget.VideoKilobits(input.Duration, audio.Bytes);
                await TranscodeAsync(path, temporary, scratch, input.Duration, videoKilobits, cancellation);
                long firstBytes = new FileInfo(temporary).Length;
                if (firstBytes > RecordingShareBudget.LimitBytes)
                {
                    File.Delete(temporary);
                    videoKilobits = RecordingShareBudget.RetryVideoKilobits(videoKilobits, firstBytes, audio.Bytes);
                    await TranscodeAsync(path, temporary, scratch, input.Duration, videoKilobits, cancellation);
                }
                if (new FileInfo(temporary).Length > RecordingShareBudget.LimitBytes)
                    throw new InvalidDataException("在保留原帧率、分辨率和音频时，副本仍超过 500 MB。");

                Publish(new("Checking"));
                Media output = await InspectAsync(temporary, scratch, cancellation);
                VerifyTiming(input, output);
                if (audio != await ReadAudioPacketsAsync(temporary, output, scratch, cancellation))
                    throw new InvalidDataException("副本的音频数据与原片不一致。");
            }

            await RunFfmpegAsync(["-threads", "2", "-i", temporary, "-map", "0:v:0", "-map", "0:a?", "-abort_on", "empty_output_stream", "-f", "null", "NUL"],
                scratch, "Checking", input.Duration, cancellation);
            long size = new FileInfo(temporary).Length;
            if (size is <= 0 or > RecordingShareBudget.LimitBytes)
                throw new InvalidDataException("副本文件大小未通过检查。");
            return (PublishFile(path, temporary, cancellation), size);
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task TranscodeAsync(string source, string output, string scratch, double duration, int kbps, CancellationToken cancellation)
    {
        string passLog = Path.Combine(scratch, "pass-" + Guid.NewGuid().ToString("N"));
        // Keep the original presentation timeline, including gaps and audio lead/lag.
        string[] options = ["-copyts", "-start_at_zero", "-threads", "2", "-noautorotate", "-i", source,
            "-map", "0:v:0", "-c:v", "libx264", "-preset", "medium", "-b:v", kbps.ToString(CultureInfo.InvariantCulture) + "k",
            "-threads:v", "2", "-pix_fmt", "yuv420p", "-fps_mode:v", "passthrough", "-enc_time_base:v", "demux", "-passlogfile", passLog];
        await RunFfmpegAsync([.. options, "-pass", "1", "-an", "-f", "null", "NUL"], scratch, "Analyzing", duration, cancellation);
        await RunFfmpegAsync([.. options, "-pass", "2", "-map", "0:a?", "-c:a", "copy", "-movflags", "+faststart", output],
            scratch, "Encoding", duration, cancellation);
    }

    private static async Task RunFfmpegAsync(string[] arguments, string directory, string phase, double duration, CancellationToken cancellation)
    {
        Publish(new(phase));
        await MediaTools.RunAsync("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "error", "-xerror", "-n", "-filter_threads", "1",
                "-progress", "pipe:1", "-nostats", .. arguments], directory, MediaTimeout, cancellation, line =>
            {
                const string key = "out_time_us=";
                if (line.StartsWith(key, StringComparison.Ordinal) && long.TryParse(line.AsSpan(key.Length), CultureInfo.InvariantCulture, out long time))
                    Publish(new(phase, Math.Clamp(time / (duration * 1_000_000), 0, 1)));
            }, background: true);
    }

    private static async Task<Media> InspectAsync(string path, string directory, CancellationToken cancellation)
    {
        string response = await MediaTools.RunAsync("ffprobe", ["-v", "error", "-show_entries",
            "format=duration:stream=codec_type,codec_name,width,height,nb_frames,avg_frame_rate,start_time,duration,sample_rate,channels", "-of", "json", path],
            directory, ProbeTimeout, cancellation, background: true);
        using var json = JsonDocument.Parse(response);
        var root = json.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || !root.TryGetProperty("format", out var format))
            throw new InvalidDataException("无法读取原片或副本的媒体信息。");
        double duration = ReadNumber(format, "duration");
        var video = streams.EnumerateArray().FirstOrDefault(stream => ReadValue(stream, "codec_type") == "video");
        if (video.ValueKind == JsonValueKind.Undefined || ReadValue(video, "codec_name") != "h264" || !double.IsFinite(duration) || duration <= 0)
            throw new InvalidDataException("无法确认原片或副本的 H.264 视频和时长。");
        double rate = ReadRate(video);
        var bounds = ReadTiming(video);
        int width = ReadInteger(video, "width"), height = ReadInteger(video, "height");
        if (width <= 0 || height <= 0 || rate <= 0 || !double.IsFinite(rate))
            throw new InvalidDataException("无法确认原片或副本的分辨率和帧率。");
        Audio[] audio = streams.EnumerateArray().Where(stream => ReadValue(stream, "codec_type") == "audio").Select(stream =>
        {
            int channels = ReadInteger(stream, "channels"), sampleRate = ReadInteger(stream, "sample_rate");
            if (ReadValue(stream, "codec_name") != "aac" || channels <= 0 || sampleRate <= 0)
                throw new InvalidDataException("无法保留此文件的音轨，请从录制历史选择原始录像。");
            return new Audio(ReadTiming(stream), channels, sampleRate);
        }).ToArray();
        _ = long.TryParse(ReadValue(video, "nb_frames"), CultureInfo.InvariantCulture, out long frames);
        return new(duration, width, height, rate, frames, bounds, audio);
    }

    private static async Task<(long Bytes, long Count)> ReadAudioPacketsAsync(string path, Media media, string directory, CancellationToken cancellation)
    {
        if (media.Audio.Length == 0) return default;
        long bytes = 0, count = 0;
        bool invalid = false;
        await MediaTools.RunAsync("ffprobe", ["-v", "error", "-select_streams", "a", "-show_packets", "-show_entries", "packet=size:packet_side_data=",
                "-of", "default=nw=1", path], directory, ProbeTimeout, cancellation, line =>
            {
                if (!line.StartsWith("size=", StringComparison.Ordinal)) return;
                if (long.TryParse(line.AsSpan("size=".Length), CultureInfo.InvariantCulture, out long packet) && packet > 0 && packet <= long.MaxValue - bytes)
                {
                    bytes += packet;
                    count++;
                }
                else invalid = true;
            }, background: true);
        if (invalid || count == 0) throw new InvalidDataException("无法确认音频数据大小。");
        return (bytes, count);
    }

    private static void VerifyTiming(Media input, Media output)
    {
        if (input.Width != output.Width || input.Height != output.Height ||
            input.Frames > 0 && input.Frames != output.Frames || Math.Abs(input.FrameRate - output.FrameRate) > 0.02 ||
            Math.Abs(input.Duration - output.Duration) > 0.25 || Math.Abs(input.Video.Duration - output.Video.Duration) > 0.15 ||
            input.Audio.Length != output.Audio.Length)
            throw new InvalidDataException("副本的分辨率、时长、帧率或轨道与原片不一致。");

        for (int index = 0; index < input.Audio.Length; index++)
        {
            Audio before = input.Audio[index], after = output.Audio[index];
            double originalOffset = before.Timing.Start - input.Video.Start;
            double resultOffset = after.Timing.Start - output.Video.Start;
            if (before.Channels != after.Channels || before.SampleRate != after.SampleRate ||
                Math.Abs(originalOffset - resultOffset) > 0.05 || Math.Abs(before.Timing.Duration - after.Timing.Duration) > 0.05)
                throw new InvalidDataException("副本音轨的格式或时间与原片不一致。");
        }
    }

    private static StreamTiming ReadTiming(JsonElement stream)
    {
        double start = ReadNumber(stream, "start_time"), duration = ReadNumber(stream, "duration");
        if (!double.IsFinite(start) || !double.IsFinite(duration) || duration <= 0)
            throw new InvalidDataException("无法读取视频或音频的时间信息。");
        return new(start, duration);
    }

    private static double ReadRate(JsonElement stream)
    {
        string[] parts = ReadValue(stream, "avg_frame_rate").Split('/');
        return parts.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out double numerator) &&
            double.TryParse(parts[1], CultureInfo.InvariantCulture, out double denominator) && denominator > 0 ? numerator / denominator : 0;
    }

    private static string ReadValue(JsonElement element, string key) => element.TryGetProperty(key, out var value) ? value.ToString() : "";
    private static int ReadInteger(JsonElement element, string key) => int.TryParse(ReadValue(element, key), CultureInfo.InvariantCulture, out int value) ? value : 0;
    private static double ReadNumber(JsonElement element, string key) => double.TryParse(ReadValue(element, key), CultureInfo.InvariantCulture, out double value)
        ? value : double.NaN;

    private static string PublishFile(string source, string temporary, CancellationToken cancellation)
    {
        string stem = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + " - 分享副本");
        for (int index = 1; ; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            string destination = index == 1 ? stem + ".mp4" : $"{stem} ({index}).mp4";
            try
            {
                File.Move(temporary, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) { }
        }
    }
}
