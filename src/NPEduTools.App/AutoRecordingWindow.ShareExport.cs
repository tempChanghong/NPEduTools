using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    private sealed record ShareCopy(Lesson Lesson, RecordingShareReceipt Receipt);
    private ShareCopy? _shareCopy;
    private Lesson? _exportLesson;
    private bool _checkingShareCopy;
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
            !_shutdown && !RecheckBusy && _realRecording.StateAvailable && _realRecording.AutomaticAvailable,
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
            row.ExportableSession is not { } session || row.Video is not { } source || !_recordRows.Any(entry => entry.SessionId == row.ExportableSession &&
                entry.OutputFile == source && CanOfferShareExport(entry))) return;

        using var export = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _shareExport = export;
        _shareYieldedToRecording = false;
        _exportLesson = new Lesson(session, row.TimeAndSubject);
        BindLocator(LocateShare, _exportLesson);
        AutomationProperties.SetName(CancelShareExportButton, "取消导出分享副本，" + row.TimeAndSubject);
        ShareExportPanel.Visibility = Visibility.Visible;
        if (_shareCopy is { } previous)
        {
            PreviousShareFeedback.Text = "上次成功 · 分享副本 · " + previous.Lesson.Label;
            PreviousShareFeedback.Visibility = Visibility.Visible;
            BindLocator(LocatePreviousShare, previous.Lesson);
            Grid.SetRow(ShareCopyActions, 1);
            LabelCopyActions(previous, previous: true);
        }
        CancelShareExportButton.Visibility = Visibility.Visible;
        CancelShareExportButton.IsEnabled = true;
        SetShareExportFeedback("正在检查原视频…", "SettingsSecondaryText");
        ShareExportFeedback.BringIntoView();
        UpdateMediaActionAvailability();

        var progress = new ShareDispatcherProgress(Dispatcher, value =>
        {
            if (_shutdown || _shareExport != export || export.IsCancellationRequested) return;
            string stage = value.Phase switch
            {
                "Inspecting" => "正在检查原视频",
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
            _shareCopy = new ShareCopy(_exportLesson, receipt);
            Grid.SetRow(ShareCopyActions, 0);
            PreviousShareFeedback.Visibility = Visibility.Collapsed;
            LocatePreviousShare.Tag = null;
            LocatePreviousShare.Visibility = Visibility.Collapsed;
            _shareFailure = OpenFailure.None;
            ClearShareOpenError();
            LabelCopyActions(_shareCopy, previous: false);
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
            if (!_shutdown) SetShareExportFeedback("本次导出失败。" + error.Message, "TeacherErrorBrush");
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
        if (_exportLesson is { } lesson) ShowLessonFeedback(ShareExportFeedback, lesson, message, brush);
    }

    private void ClearShareOpenError()
    {
        ShareOpenError.Text = "";
        AutomationProperties.SetName(ShareOpenError, "");
    }

    private void LabelCopyActions(ShareCopy copy, bool previous)
    {
        string context = previous ? "上次成功，" : "";
        OpenShareCopy.Content = previous ? "打开上次副本" : "打开分享副本";
        OpenShareCopy.SetResourceReference(StyleProperty, previous ? "TeacherButton" : "TeacherPrimary");
        AutomationProperties.SetName(OpenShareCopy, "打开分享副本，" + context + copy.Lesson.Label);
        AutomationProperties.SetName(OpenShareCopyFolder, "打开副本文件夹，" + context + copy.Lesson.Label);
    }

    private async void OpenShareCopyClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || _checkingShareCopy || _shareCopy is not { } copy) return;
        _checkingShareCopy = true;
        ShareCopyActions.IsEnabled = false;
        try
        {
            await RecordingShareExportClient.VerifyReceiptFileAsync(copy.Receipt);
            if (_shutdown || !ReferenceEquals(copy, _shareCopy)) return;
            string file = copy.Receipt.OutputFile;
            bool folder = sender == OpenShareCopyFolder;
            var failure = OpenPath(folder ? Path.GetDirectoryName(file) : file, folder, _shareFailure);
            if (_shutdown || !ReferenceEquals(copy, _shareCopy)) return;
            _shareFailure = failure;
            if (failure == OpenFailure.None) ClearShareOpenError();
            else ShowLessonFeedback(ShareOpenError, copy.Lesson, OpenMessage(failure, parts: false, share: true), "TeacherErrorBrush");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (_shutdown || !ReferenceEquals(copy, _shareCopy)) return;
            ShowLessonFeedback(ShareOpenError, copy.Lesson, "无法核实分享副本，请检查文件是否已移动或重新导出。", "TeacherWarningBrush");
            ShareOpenError.BringIntoView();
        }
        finally
        {
            _checkingShareCopy = false;
            if (!_shutdown) ShareCopyActions.IsEnabled = true;
        }
    }
}
