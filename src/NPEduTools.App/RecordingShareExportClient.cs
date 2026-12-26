using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal sealed record RecordingShareProgress(string Phase, double? Fraction);
internal sealed record RecordingShareReceipt(string OutputFile, long Bytes);

internal static class RecordingShareExportClient
{
    internal const long MaximumBytes = 500_000_000;
    private sealed record WorkerMessage(string? Phase, double? Fraction, string? OutputFile, long Bytes, string? Error);

    public static bool IsMp4Path(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase);

    public static async Task<RecordingShareReceipt> ExportAsync(string source, IProgress<RecordingShareProgress> progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMp4Path(source)) throw new InvalidDataException("无法确认原始视频的位置。");

        string executable = Path.Combine(AppContext.BaseDirectory, "Recorder", "NPEduTools.Recorder.exe");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("--export-share");
        info.ArgumentList.Add(source);
        using var process = Process.Start(info) ?? throw new IOException("无法启动分享副本导出组件。");
        var output = ReadOutputAsync(process.StandardOutput, progress);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var completion = Task.WhenAll(process.WaitForExitAsync(), output, errors);
        try { await completion.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CancelWorkerAsync(process, completion).ConfigureAwait(false);
            if (!completion.IsCompletedSuccessfully || process.ExitCode != 0 || (await output.ConfigureAwait(false))?.Phase != "Saved") throw;
        }

        var result = await output.ConfigureAwait(false);
        if (process.ExitCode == 5 && result?.Phase == "Canceled") throw new OperationCanceledException("导出已取消。", cancellationToken);
        if (process.ExitCode != 0 || result?.Phase != "Saved")
        {
            string? detail = result is { Phase: "Failed" } ? result.Error : null;
            throw new IOException(string.IsNullOrWhiteSpace(detail) ? "分享副本未能导出，请检查原视频和保存位置。" : detail[..Math.Min(detail.Length, 300)]);
        }
        var receipt = ValidateReceipt(source, result.OutputFile, result.Bytes);
        await VerifyReceiptFileAsync(receipt).ConfigureAwait(false);
        return receipt;
    }

    private static async Task<WorkerMessage?> ReadOutputAsync(StreamReader reader, IProgress<RecordingShareProgress> progress)
    {
        WorkerMessage? result = null;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.Length > 16_384 || result is not null) continue;
            WorkerMessage? message;
            try { message = JsonSerializer.Deserialize<WorkerMessage>(line, RecordingContract.Json); }
            catch (JsonException) { continue; }
            if (string.IsNullOrWhiteSpace(message?.Phase)) continue;
            if (message.Phase is "Saved" or "Canceled" or "Failed") result = message;
            else if (message.Phase is "Inspecting" or "Copying" or "Analyzing" or "Encoding" or "Checking")
                progress.Report(new(message.Phase, message.Fraction is >= 0 and <= 1 ? message.Fraction : null));
        }
        return result;
    }

    internal static RecordingShareReceipt ValidateReceipt(string source, string? output, long bytes)
    {
        if (!IsMp4Path(source) || !IsMp4Path(output) || bytes is <= 0 or > MaximumBytes)
            throw new InvalidDataException("导出组件未返回可确认的分享副本。");
        string original = Path.GetFullPath(source);
        string exported = Path.GetFullPath(output!);
        if (string.Equals(original, exported, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(original), Path.GetDirectoryName(exported), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("导出组件未返回可确认的分享副本。");
        return new(exported, bytes);
    }

    internal static async Task VerifyReceiptFileAsync(RecordingShareReceipt receipt)
    {
        var check = Task.Run(() =>
        {
            var file = new FileInfo(receipt.OutputFile);
            if (!file.Exists || file.Length != receipt.Bytes)
                throw new IOException("保存位置中的分享副本与导出回执不符，请检查文件后重试。");
        });
        try { await check.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
        catch (TimeoutException error)
        { throw new IOException("分享副本核对超时，请查看原视频所在的文件夹。", error); }
    }

    private static async Task CancelWorkerAsync(Process process, Task completion)
    {
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            if (!process.HasExited)
            {
                await process.StandardInput.WriteLineAsync("cancel".AsMemory(), grace.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(grace.Token).ConfigureAwait(false);
            }
            await completion.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        }
    }
}
