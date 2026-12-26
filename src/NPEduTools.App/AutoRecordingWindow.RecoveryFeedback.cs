using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed class RecoveryProblem(RecordingRecoveryFailure receipt, string message) : IOException(message)
    {
        public RecordingRecoveryFailure Receipt { get; } = receipt;
    }

    private string? _recoveryFolder;
    private Lesson? _recoveryLesson;
    private int _recoveryOpenRequest;
    internal Action<string> CopyRecoveryText { get; set; } = Clipboard.SetText;

    private static bool IsPartName(string? name) => name is { Length: 13 } &&
        name.StartsWith("part-", StringComparison.Ordinal) && name.EndsWith(".mkv", StringComparison.Ordinal) &&
        name.AsSpan(5, 4).IndexOfAnyExceptInRange('0', '9') < 0;

    internal static IOException ReadRecoveryFailure(string json, string message)
    {
        // Exit 4 used to have only stderr. An unknown or malformed receipt must not
        // supply a count, an output path or a folder action.
        if (json.Length is > 0 and <= 4096)
        {
            try
            {
                var failure = JsonSerializer.Deserialize<RecordingRecoveryFailure>(json, RecordingContract.Json);
                if (failure is { Version: 1, Parts: { } parts } &&
                    (failure is { Code: "NoUsableParts", Total: > 0 and <= 9999 } &&
                        parts.Length == Math.Min(failure.Total, RecordingRecoveryFailure.PreviewLimit) &&
                        parts.All(IsPartName) && parts.Distinct().Count() == parts.Length ||
                     failure is { Code: "LowSpace" or "MissingTools", Total: 0 } && parts.Length == 0))
                    return new RecoveryProblem(failure, message);
            }
            catch (JsonException) { }
        }
        return new IOException(message);
    }

    private static string PartPreview(string label, string[] parts, int? total)
    {
        int shown = Math.Min(parts.Length, RecordingRecoveryFailure.PreviewLimit);
        string header = total is int count
            ? $"{label} {count} 段" + (count > shown ? $"，显示前 {shown} 段，另有 {count - shown} 段已省略。" : "。")
            : $"详情不全，片段总数未知。仅显示收到的 {shown} 个完整文件名。";
        return header + (shown == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, parts.Take(shown)));
    }

    private async Task ShowRecoveryFailureAsync(Lesson lesson, string directory, Exception error)
    {
        var receipt = (error as RecoveryProblem)?.Receipt;
        string message = error.Message.Trim();
        const string prefix = "恢复失败，原始片段已保留：";
        if (message.StartsWith(prefix, StringComparison.Ordinal)) message = message[prefix.Length..];
        const string legacy = "清单中的片段均不可恢复";
        bool noParts = receipt?.Code == "NoUsableParts" || receipt is null && message.StartsWith(legacy, StringComparison.Ordinal);
        string summary;
        if (noParts)
        {
            // Legacy text may end mid-name or exactly at a delimiter. Never derive
            // a total from the number of names we can still read.
            var names = receipt?.Parts ?? message[legacy.Length..].TrimStart('：', ':').TrimEnd('。')
                .Split('、', StringSplitOptions.TrimEntries).Where(IsPartName).Distinct().ToArray();
            SetRecoveryDetails(lesson, PartPreview("不可恢复", names, receipt?.Total));
            summary = receipt is null ? "没有可恢复的片段。请检查原文件。" : $"{receipt.Total} 个片段均无法恢复。请检查原文件。";
        }
        else if (receipt?.Code == "LowSpace" || message.Contains("空间不足"))
            summary = "保存空间不足，请释放空间后重试。";
        else if (receipt?.Code == "MissingTools" || message.Contains("录制组件缺失") ||
                 error is System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 })
            summary = "录制组件缺失，请使用包含 FFmpeg 的完整程序包。";
        else if (message.StartsWith("录制组件正忙", StringComparison.Ordinal))
            summary = "录制组件正忙，请等当前录制或恢复结束后重试。";
        else
        {
            summary = "未能恢复视频，请检查保留片段和保存位置。";
            if (message.Length > 0)
                SetRecoveryDetails(lesson, message.Length >= 300
                    ? "详情可能不全。" + Environment.NewLine + message[..Math.Min(message.Length, 2048)] : message);
        }
        ShowLessonFeedback(RecoveryFeedback, lesson, summary, "TeacherErrorBrush");
        if (!noParts) return;
        CancelRecovery.Visibility = Visibility.Collapsed;
        var attempt = _recovery;
        if (await FolderAvailableAsync(directory) && !_shutdown && attempt == _recovery &&
            Equals(LocateRecovery.Tag, lesson.Session) && CurrentRecoveryFolder(directory))
        {
            _recoveryFolder = directory;
            AutomationProperties.SetName(OpenRecoveryParts, "打开保留片段，" + lesson.Label);
            RefreshRecoveryFolder();
        }
    }

    private static async Task<bool> FolderAvailableAsync(string folder)
    {
        // The recording volume may be offline. A slow path check must not keep media actions locked.
        try { return await Task.Run(() => Directory.Exists(folder)).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return false; }
    }

    private bool CurrentRecoveryFolder(string folder) =>
        LocateRecovery.Tag is Guid session && _recordRows.Any(entry => entry.SessionId == session &&
            CanOfferRecovery(entry) && entry.RecoveryDirectory == folder);

    private void RefreshRecoveryFolder()
    {
        bool available = _recoveryFolder is { } folder && CurrentRecoveryFolder(folder);
        OpenRecoveryParts.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available && _recoveryFolder is not null)
        {
            _recoveryOpenRequest++;
            _recoveryFolder = null;
            RecoveryOpenError.Text = "";
        }
    }

    private void OpenRecoveredVideoClicked(object sender, RoutedEventArgs e)
    {
        if (_recoveredVideo is not { } file) return;
        int request = ++_recoveryOpenRequest;
        bool opened = TryOpenRecordingPath(file);
        if (!_shutdown && request == _recoveryOpenRequest)
            ShowRecoveryOpenResult(opened ? "" : "无法打开恢复视频。请检查保存位置。");
    }

    private void ShowRecoveryOpenResult(string message)
    {
        RecoveryOpenError.Text = message.Length > 0 && _recoveryLesson is { } lesson
            ? $"{lesson.Label} · {message}" : message;
        if (message.Length > 0) RecoveryOpenError.BringIntoView();
    }

    private async void OpenRecoveryPartsClicked(object sender, RoutedEventArgs e)
    {
        if (_recoveryFolder is not { } folder || !CurrentRecoveryFolder(folder)) return;
        int request = ++_recoveryOpenRequest;
        bool exists = await FolderAvailableAsync(folder);
        if (_shutdown || request != _recoveryOpenRequest || _recoveryFolder != folder || !CurrentRecoveryFolder(folder)) return;
        bool opened = exists && TryOpenRecordingPath(folder);
        if (!_shutdown && request == _recoveryOpenRequest)
            ShowRecoveryOpenResult(opened ? "" : "无法打开保留片段。请检查保存位置。");
    }

    // A single attempt offers either its recovered video or the retained parts after failure.
    private void ResetRecoveryResult(Lesson lesson)
    {
        _recoveryOpenRequest++;
        _recoveryLesson = lesson;
        BindLocator(LocateRecovery, lesson);
        RecoveryOpenError.Text = "";
        _recoveredVideo = _recoveryFolder = null;
        OpenRecoveredVideo.ToolTip = null;
        OpenRecoveredVideo.Visibility = OpenRecoveryParts.Visibility = ToggleRecoveryDetails.Visibility = Visibility.Collapsed;
        RecoveryDetails.Clear();
        SetDetailsExpanded(false);
    }

    private void SetRecoveryDetails(Lesson lesson, string text)
    {
        RecoveryDetails.Text = text;
        AutomationProperties.SetName(RecoveryDetails, "恢复详情，" + lesson.Label);
        ToggleRecoveryDetails.Visibility = Visibility.Visible;
    }

    private void SetDetailsExpanded(bool expanded)
    {
        RecoveryCopyStatus.Text = "";
        ToggleRecoveryDetails.Content = expanded ? "收起详情" : "查看详情";
        RecoveryResult.Height = expanded ? HistoryMessages.MaxHeight : double.NaN;
        RecoveryDetailsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleRecoveryDetailsClicked(object sender, RoutedEventArgs e)
    {
        bool expand = !RecoveryDetailsPanel.IsVisible;
        SetDetailsExpanded(expand);
        if (!expand) return;
        RecoveryDetails.Focus();
        RecoveryDetails.Select(0, 0);
        RecoveryDetails.ScrollToHome();
        RecoveryResult.BringIntoView();
    }

    private void RecoveryDetailsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        SetDetailsExpanded(false);
        ToggleRecoveryDetails.Focus();
    }

    private void CopyRecoveryDetailsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            CopyRecoveryText(RecoveryFeedback.Text + Environment.NewLine + RecoveryDetails.Text);
            RecoveryCopyStatus.Text = "已复制";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            RecoveryCopyStatus.Text = "剪贴板忙，请重试";
        }
    }
}
