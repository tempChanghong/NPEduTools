using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed record MediaActionAvailability(bool CanRecover, bool CanExport, bool CanRecheck, double ActionWidth);
    private sealed class ShareDispatcherProgress(Dispatcher dispatcher, Action<RecordingShareProgress> report) : IProgress<RecordingShareProgress>
    {
        public void Report(RecordingShareProgress value) => dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => report(value)));
    }
    private CancellationTokenSource? _shareExport;
    private bool _shareYieldedToRecording;
    private string? _shareCopy;
    internal Func<string, IProgress<RecordingShareProgress>, CancellationToken, Task<RecordingShareReceipt>> ShareExporter { get; set; } =
        RecordingShareExportClient.ExportAsync;

    private static bool CanOfferShareExport(RecordingExecution entry) =>
        entry.Phase == "Recorded" && RecordingShareExportClient.IsMp4Path(entry.OutputFile);

    private bool MediaActionIdle => _recovery is null && _shareExport is null;
    private bool CanStartShareExport => !_shutdown && MediaActionIdle && _realRecording.StateAvailable && !_realRecording.State.Active;

    private void UpdateMediaActionAvailability()
    {
        if (RealEvents is null) return;
        RecoveryReview.Revalidate();
        double actionWidth = Math.Clamp(RealEvents.ActualWidth * .46, 140, 344);
        RealEvents.Tag = new MediaActionAvailability(MediaActionIdle && (!_realRecording.StateAvailable || !_realRecording.State.Active),
            CanStartShareExport,
            !_shutdown && _recheckSession is null && _realRecording.StateAvailable && _realRecording.AutomaticAvailable,
            actionWidth);
    }

    private void HistorySizeChanged(object sender, SizeChangedEventArgs e) => UpdateMediaActionAvailability();

    private async void ExportShareCopyClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ExecutionRow { CanExportShare: true } row }) return;
        await (await Dispatcher.InvokeAsync(() => ExportShareCopyAsync(row)));
    }

    private async Task ExportShareCopyAsync(ExecutionRow row)
    {
        if (!CanStartShareExport ||
            row.Video is not { } source || !_recordRows.Any(entry => entry.SessionId == row.ExportableSession &&
                entry.OutputFile == source && CanOfferShareExport(entry))) return;

        using var export = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _shareExport = export;
        _shareYieldedToRecording = false;
        _shareCopy = null;
        ShareExportPanel.ToolTip = row.TimeAndSubject;
        ShareExportPanel.Visibility = Visibility.Visible;
        OpenShareCopy.Visibility = OpenShareCopyFolder.Visibility = Visibility.Collapsed;
        CancelShareExportButton.Visibility = Visibility.Visible;
        CancelShareExportButton.IsEnabled = true;
        SetShareExportFeedback("正在检查原录课视频…", "SettingsSecondaryText");
        UpdateMediaActionAvailability();

        var progress = new ShareDispatcherProgress(Dispatcher, value =>
        {
            if (_shutdown || _shareExport != export || export.IsCancellationRequested) return;
            string stage = value.Phase switch
            {
                "Inspecting" => "正在检查原录课视频",
                "Copying" => "正在创建分享副本",
                "Analyzing" => "正在分析视频",
                "Checking" => "正在校验分享副本",
                _ => "正在导出分享副本（上限 500 MB）"
            };
            SetShareExportFeedback(value.Fraction is { } fraction ? $"{stage} · {fraction:P0}" : stage + "…", "SettingsSecondaryText");
        });
        try
        {
            var receipt = await ShareExporter(source, progress, export.Token);
            if (_shutdown) return;
            _shareCopy = receipt.OutputFile;
            SetShareExportFeedback($"已导出分享副本（{receipt.Bytes / 1_000_000d:0.##} MB）。", "TeacherSuccessBrush");
            OpenShareCopy.ToolTip = receipt.OutputFile;
            OpenShareCopy.Visibility = OpenShareCopyFolder.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            if (!_shutdown) SetShareExportFeedback(_shareYieldedToRecording ? "录课即将开始，已取消本次导出。" :
                "已取消导出分享副本。", "TeacherWarningBrush");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException or JsonException or ArgumentException or NotSupportedException)
        {
            if (!_shutdown) SetShareExportFeedback("导出分享副本失败。" + error.Message, "TeacherErrorBrush");
        }
        finally
        {
            _shareExport = null;
            if (!_shutdown)
            {
                CancelShareExportButton.Visibility = Visibility.Collapsed;
                UpdateMediaActionAvailability();
            }
        }
    }

    private void CancelShareExportClicked(object sender, RoutedEventArgs e) => CancelShareExport(nextRecording: false);

    private void CancelShareExport(bool nextRecording)
    {
        if (_shareExport is not { IsCancellationRequested: false } export) return;
        _shareYieldedToRecording = nextRecording;
        CancelShareExportButton.IsEnabled = false;
        SetShareExportFeedback(nextRecording ? "录课即将开始，正在取消导出…" : "正在取消导出…", "TeacherWarningBrush");
        export.Cancel();
    }

    private void SetShareExportFeedback(string message, string brush)
    {
        if (ShareExportFeedback.Text == message) return;
        ShareExportFeedback.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brush);
        ShareExportFeedback.Text = message;
        UIElementAutomationPeer.FromElement(ShareExportFeedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OpenShareCopyClicked(object sender, RoutedEventArgs e) => OpenLatestPath(_shareCopy);
    private void OpenShareCopyFolderClicked(object sender, RoutedEventArgs e) =>
        OpenLatestPath(_shareCopy is null ? null : Path.GetDirectoryName(_shareCopy));
}
