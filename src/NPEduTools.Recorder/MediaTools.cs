using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NPEduTools.Contracts;
using NPEduTools.Core;
using Forms = System.Windows.Forms;

namespace NPEduTools.Recorder;

internal static class MediaTools
{
    public static string Tool(string name) => Path.Combine(AppContext.BaseDirectory, "Tools", name + ".exe");
    public static RecordingEnvironment Probe()
    {
        var displays = Forms.Screen.AllScreens.Select((s, i) => new RecordingDisplay(s.DeviceName,
            $"屏幕 {i + 1}{(s.Primary ? "（主屏）" : "")} · {s.Bounds.Width} × {s.Bounds.Height}",
            s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.Primary)).ToArray();
        RecordingDevice[] microphones = [], speakers = [];
        try
        {
            using var devices = new MMDeviceEnumerator();
            microphones = Devices(devices, DataFlow.Capture);
            speakers = Devices(devices, DataFlow.Render);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        bool ready = File.Exists(Tool("ffmpeg")) && File.Exists(Tool("ffprobe"));
        return new(ready, ready ? null : "录制组件缺失。请完整解压包含 FFmpeg 的 NPEduTools 程序包后重新检测；旧版精简包请按其安装说明补齐组件。", displays, microphones, speakers);
    }
    private static RecordingDevice[] Devices(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var result = new List<RecordingDevice>();
        string? defaultId = null;
        try
        {
            using var current = enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
            defaultId = current.ID;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        { /* This role currently has no default. Explicit active endpoints are still usable. */ }
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device) result.Add(new(device.ID, device.FriendlyName, device.ID == defaultId));
        }
        return result.ToArray();
    }
    public static ProcessStartInfo StartInfo(string tool, IEnumerable<string> arguments, string? directory = null)
    {
        var info = new ProcessStartInfo(Tool(tool))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = directory ?? AppContext.BaseDirectory
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
    public static async Task<string> RunAsync(string tool, IEnumerable<string> arguments, string directory, TimeSpan timeout,
        CancellationToken cancellation = default, Action<string>? onOutputLine = null, bool background = false)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(StartInfo(tool, arguments, directory)) ?? throw new IOException("无法启动媒体处理进程。");
        using var job = new ProcessJob();
        job.Add(process);
        if (background) PreferBackgroundPriority(process);
        var output = onOutputLine is null ? process.StandardOutput.ReadToEndAsync() : ReadLinesAsync(process.StandardOutput, onOutputLine);
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(timeout, cancellation); }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            job.Dispose();
            try { await Task.WhenAll(process.WaitForExitAsync(), output, errors).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException or IOException) { }
            throw;
        }
        string stderr = await errors;
        if (process.ExitCode != 0) throw new IOException($"媒体处理失败（{process.ExitCode}）：{stderr[..Math.Min(stderr.Length, 700)]}");
        return await output;
    }

    public static void PreferBackgroundPriority(Process process)
    {
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line) onLine(line);
        return "";
    }
    public static async Task<double> VerifyAsync(string path, bool audio, int width, int height)
    {
        using var json = await InspectMediaAsync(path, fragment: false);
        VerifyStreams(json, audio, width, height);
        if (!double.TryParse(json.RootElement.GetProperty("format").GetProperty("duration").GetString(), CultureInfo.InvariantCulture, out double duration) ||
            !double.IsFinite(duration) || duration <= 0) throw new InvalidDataException("成片检查未通过，原始片段已保留。");
        return duration;
    }

    public static async Task<double> VerifyMergedAsync(string path, bool audio, int width, int height,
        double expected, int fps, int parts)
    {
        using var json = await InspectMediaAsync(path, fragment: false);
        VerifyStreams(json, audio, width, height);
        static double Duration(JsonElement item) =>
            item.TryGetProperty("duration", out var value) && value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), CultureInfo.InvariantCulture, out double seconds) ? seconds : double.NaN;

        var actual = Duration(json.RootElement.GetProperty("format"));
        RecordingMergeCheck.RequireDuration(expected, actual, fps, parts);
        // Container duration alone can hide a truncated video behind a longer audio track.
        foreach (var stream in json.RootElement.GetProperty("streams").EnumerateArray())
            if (HasText(stream, "codec_type", "video") || audio && HasText(stream, "codec_type", "audio"))
                RecordingMergeCheck.RequireDuration(expected, Duration(stream), fps, parts);

        // A faststart header can advertise the complete duration even after losing the tail.
        List<string> args = ["-v", "error", "-xerror", "-err_detect", "explode", "-abort_on", "empty_output_stream"];
        if (actual > 6) args.AddRange(["-sseof", "-6"]);
        args.AddRange(["-i", path, "-map", "0:v:0"]);
        if (audio) args.AddRange(["-map", "0:a:0"]);
        args.AddRange(["-f", "null", "-"]);
        try { await RunAsync("ffmpeg", args, Path.GetDirectoryName(path)!, TimeSpan.FromSeconds(20)); }
        catch (Exception e) when (e is IOException or TimeoutException)
        { throw new InvalidDataException("成片末尾未通过播放检查，原片已保留。请在录制记录中核对。", e); }
        return actual;
    }

    public static async Task VerifyRecoveryFragmentAsync(string path, bool audio, int width, int height, TimeSpan timeout)
    {
        // An interrupted MKV can have decodable clusters even when its duration was never written.
        using var json = await InspectMediaAsync(path, fragment: true);
        VerifyStreams(json, audio, width, height);
        await DecodeRecoveryMediaAsync(path, audio, fragment: true, timeout);
    }

    public static Task<string> DecodeRecoveryMediaAsync(string path, bool audio, bool fragment, TimeSpan timeout)
    {
        List<string> arguments = ["-v", "error", "-xerror", "-abort_on", "empty_output_stream"];
        if (fragment) arguments.AddRange(["-f", "matroska"]);
        arguments.AddRange(["-i", path, "-map", "0:v", "-map", audio ? "0:a" : "0:a?"]);
        arguments.AddRange(["-f", "null", "-"]);
        return RunAsync("ffmpeg", arguments, Path.GetDirectoryName(path)!, timeout);
    }

    private static async Task<JsonDocument> InspectMediaAsync(string path, bool fragment)
    {
        List<string> arguments = ["-v", "error"];
        if (fragment) arguments.AddRange(["-f", "matroska"]);
        arguments.AddRange(["-show_entries", "format=duration:stream=codec_type,codec_name,width,height,duration", "-of", "json", path]);
        return JsonDocument.Parse(await RunAsync("ffprobe", arguments, Path.GetDirectoryName(path)!, TimeSpan.FromSeconds(15)));
    }

    private static void VerifyStreams(JsonDocument json, bool audio, int width, int height)
    {
        if (!json.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array ||
            !streams.EnumerateArray().Any(stream => HasText(stream, "codec_type", "video") && HasText(stream, "codec_name", "h264") &&
                HasNumber(stream, "width", width) && HasNumber(stream, "height", height)) ||
            audio && !streams.EnumerateArray().Any(stream => HasText(stream, "codec_type", "audio") && HasText(stream, "codec_name", "aac")))
            throw new InvalidDataException("媒体格式检查未通过，原始片段已保留。");
    }

    private static bool HasText(JsonElement element, string name, string expected) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static bool HasNumber(JsonElement element, string name, int expected) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number == expected;
    public static long FreeSpace(string directory, bool queryNetwork = false)
    {
        // During capture, do not add a remote volume request to the per-second health check.
        try { return RecordingStorage.ReadAvailableBytes(directory, queryNetwork) ?? long.MaxValue; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return long.MaxValue; }
    }
}
