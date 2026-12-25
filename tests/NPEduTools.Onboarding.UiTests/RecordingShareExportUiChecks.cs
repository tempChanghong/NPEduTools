using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckShareExportReceipt(string original)
    {
        var folder = Path.GetDirectoryName(original)!;
        string copy = Path.Combine(folder, "share-fixture.mp4");
        var receipt = RecordingShareExportClient.ValidateReceipt(original, copy, 15_000_000);
        Assert(receipt.OutputFile == copy && receipt.Bytes == 15_000_000,
            "the share-export receipt lost the distinct output path or size");

        string[] rejected = [original, Path.Combine(folder, "other", "elsewhere.mp4"), Path.Combine(folder, "invalid.txt"), "relative.mp4"];
        foreach (string invalid in rejected)
        {
            try
            {
                RecordingShareExportClient.ValidateReceipt(original, invalid, 15_000_000);
                Assert(false, "an unrelated, relative or original file was accepted as a share copy");
            }
            catch (InvalidDataException) { }
        }
        long boundary = RecordingShareExportClient.ValidateReceipt(original, copy, 500_000_000).Bytes;
        Assert(boundary == 500_000_000, "the decimal 500 MB boundary was rejected");
        try
        {
            RecordingShareExportClient.ValidateReceipt(original, copy, 500_000_001);
            Assert(false, "a receipt larger than the decimal 500 MB ceiling was accepted");
        }
        catch (InvalidDataException) { }
        try
        {
            File.WriteAllBytes(copy, new byte[71]);
            RecordingShareExportClient.VerifyReceiptFileAsync(new(copy, 71)).GetAwaiter().GetResult();
            try
            {
                RecordingShareExportClient.VerifyReceiptFileAsync(new(copy, 72)).GetAwaiter().GetResult();
                Assert(false, "the worker receipt was accepted despite a mismatched file length");
            }
            catch (IOException) { }
            try
            {
                RecordingShareExportClient.VerifyReceiptFileAsync(new(Path.Combine(folder, "missing-share-fixture.mp4"), 71)).GetAwaiter().GetResult();
                Assert(false, "the worker receipt was accepted despite a missing file");
            }
            catch (IOException) { }
        }
        finally { File.Delete(copy); }
        Checks.Add("A share-export receipt must describe a distinct absolute MP4 beside the original video with size at or below the decimal 500 MB limit.");
    }

    private static void CheckShareExportControls(Window main, AutoRecordingWindow plan, Func<int, ListBoxItem> row,
        Action<RecordingState> apply, Action markUnavailable, string video, string capture, Action<string> switchLesson)
    {
        Button RowButton(int index, string content) => FlowElements<Button>(row(index)).Single(button => Equals(button.Content, content));
        Button Control(string name) => (Button)plan.FindName(name);
        Button ExportButton() => RowButton(0, "导出分享副本");
        void ClickButton(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"{button.Content} is unavailable");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            main.UpdateLayout();
        }
        void Idle() => apply(new("Idle", "准备录制"));
        string copy = Path.Combine(Path.GetDirectoryName(video)!, Path.GetFileNameWithoutExtension(video) + " - 分享副本.mp4");
        var feedback = (TextBlock)plan.FindName("ShareExportFeedback");
        var historyFilter = (ComboBox)plan.FindName("RecordFilter");
        double idleFilterHeight = historyFilter.ActualHeight;
        var cancel = Control("CancelShareExportButton");
        var open = Control("OpenShareCopy");
        var folder = Control("OpenShareCopyFolder");
        apply(new("Recording", "隔离录课"));
        Assert(!ExportButton().IsEnabled, "a running recording admitted share export");
        markUnavailable();
        Assert(!ExportButton().IsEnabled, "unconfirmed recording availability admitted share export");
        Idle();
        Button entry = ExportButton();
        Assert(entry.IsEnabled && entry.MinHeight >= 44 &&
            AutomationProperties.GetName(entry).Contains("导出分享副本") &&
            entry.ToolTip?.ToString()?.Contains("上限为 500 MB") == true,
            "the saved recording has no reachable and accurately labelled share action");
        var entryRow = row(0);
        foreach (var button in FlowElements<Button>(entryRow).Where(button => button.IsVisible))
        {
            var position = button.TranslatePoint(new Point(), entryRow);
            Assert(position.X >= 0 && position.X + button.ActualWidth <= entryRow.ActualWidth + 1,
                $"the compact history row clips {button.Content}");
        }

        CancellationToken exportToken = default;
        plan.ShareExporter = (source, progress, token) =>
        {
            Assert(source == video, "the selected saved history row was not passed to the exporter");
            exportToken = token;
            progress.Report(new("Encoding", .42));
            return new TaskCompletionSource<RecordingShareReceipt>(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
        };
        ClickButton(entry);
        PumpUntil(() => feedback.Text.Contains("42", StringComparison.Ordinal), "worker progress was not presented");
        const string label = "语文 · 2026-12-04 10:30";
        Assert(feedback.Text.Contains(label) && AutomationProperties.GetName(feedback).Contains(label) &&
            AutomationProperties.GetName(cancel).Contains(label), "share progress lost its lesson");
        var pendingExporter = plan.ShareExporter;
        Assert(feedback.Text.Contains("500 MB") && cancel.IsEnabled && cancel.IsVisible && !open.IsVisible &&
            !ExportButton().IsEnabled && !RowButton(1, "仅恢复可用片段").IsEnabled && RowButton(0, "打开原视频").IsEnabled,
            "export did not preserve the original action and reserve an exclusive, cancellable media task");
        Snapshot(main, capture + "-share-export-progress.png");
        apply(new("Starting", "开始新一节录课"));
        PumpUntil(() => exportToken.IsCancellationRequested && !cancel.IsVisible && feedback.Text.Contains("录课即将开始，已取消本次导出"),
            "new lesson did not cancel the active export");
        Assert(!ExportButton().IsEnabled && !open.IsVisible, "a preempted copy was shown as complete or admitted a new export");

        Idle();
        ClickButton(ExportButton());
        ClickButton(cancel);
        PumpUntil(() => exportToken.IsCancellationRequested && !cancel.IsVisible && feedback.Text.Contains("已取消导出分享副本"),
            "explicit cancellation did not release the exporter");
        Assert(ExportButton().IsEnabled && RowButton(1, "仅恢复可用片段").IsEnabled && !open.IsVisible,
            "cancelling export prevented restoration of history actions or advertised an output");

        plan.ShareExporter = (source, _, _) => Task.FromResult(RecordingShareExportClient.ValidateReceipt(source, copy, 49_200_000));
        ClickButton(ExportButton());
        Assert(open.IsVisible && folder.IsVisible && !cancel.IsVisible && feedback.Text.Contains("已导出分享副本") &&
            RowButton(0, "打开原视频").IsEnabled && row(0).Content.ToString()!.Contains(video) && open.ToolTip?.ToString() == copy,
            "the completed share receipt replaced the original history item or did not produce independent actions");
        Assert(historyFilter.VerticalAlignment == VerticalAlignment.Top && Math.Abs(historyFilter.ActualHeight - idleFilterHeight) < 1,
            "the share result stretched the history filter alongside the status region");
        Snapshot(main, capture + "-share-export-saved.png");
        var search = (TextBox)plan.FindName("RecordSearch");
        var previous = (TextBlock)plan.FindName("PreviousShareFeedback");
        var list = (ListBox)plan.FindName("RealEvents");
        search.Text = "地理";
        main.UpdateLayout();
        Assert(list.Items.Count == 1 && feedback.Text.Contains(label) && AutomationProperties.GetName(open).Contains(label) &&
            AutomationProperties.GetName(folder).Contains(label), "filter lost the source lesson of a successful export");
        Snapshot(main, capture + "-share-filtered.png");
        ClickButton(Control("LocateShare"));
        Assert(search.Text.Length == 0 && list.SelectedItem?.ToString()?.Contains(label) == true, "locator missed original recording");
        plan.ShareExporter = pendingExporter;
        ClickButton(ExportButton());
        Assert(Equals(open.Content, "打开上次副本") && previous.IsVisible && previous.Text.Contains("上次成功") && previous.Text.Contains(label) &&
            open.IsVisible && folder.IsVisible && cancel.IsVisible, "new export hid the last good output");
        ClickButton(cancel);
        PumpUntil(() => !cancel.IsVisible, "second cancellation stalled");
        Assert(open.IsVisible && folder.IsVisible && previous.IsVisible && feedback.Text.Contains("已取消"), "cancel hid last copy");
        ClickButton(ExportButton());
        apply(new("Recording", "隔离录课"));
        PumpUntil(() => !cancel.IsVisible, "preemption stalled");
        Assert(previous.IsVisible && open.IsVisible && feedback.Text.Contains("录课即将开始"), "preemption hid last copy");
        Idle();
        plan.ShareExporter = (_, _, _) => throw new IOException("无法创建副本。");
        string other = Path.Combine(_output, "other-lesson", "math.mp4");
        switchLesson(other);
        search.Text = "数学";
        main.UpdateLayout();
        ClickButton(ExportButton());
        Assert(feedback.Text.Contains("本次导出失败") && feedback.Text.Contains("数学") &&
            previous.Text.Contains("语文") && previous.IsVisible && Equals(folder.Content, "打开副本文件夹") &&
            AutomationProperties.GetName(folder).Contains("语文"), "the latest failure displaced the previous lesson");
        var originalFolder = RowButton(0, "打开原视频文件夹");
        Assert(AutomationProperties.GetName(originalFolder).Contains("数学"), "missing original lesson on folder action");
        Snapshot(main, capture + "-different-lessons.png");

        // Exercise the real receipt check and both click handlers without launching Explorer.
        var launch = plan.OpenRecordingPath;
        var opened = new List<string>();
        using (var fixture = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete,
                   4096, FileOptions.DeleteOnClose))
        {
            fixture.SetLength(49_200_000);
            plan.OpenRecordingPath = opened.Add;
            try
            {
                ClickButton(folder);
                PumpUntil(() => folder.IsEnabled && opened.Count == 1, "the prior receipt's folder did not open");
                ClickButton(originalFolder);
                Assert(opened.SequenceEqual(new[] { Path.GetDirectoryName(copy), Path.GetDirectoryName(other) }),
                    "the last share and filtered original did not retain distinct destinations");
                plan.OpenRecordingPath = _ => throw new System.ComponentModel.Win32Exception();
                ClickButton(open);
                PumpUntil(() => open.IsEnabled && plan.ShareOpenError.Text.Contains("无法打开分享副本"),
                    "verified copy launch failure was mistaken for invalid receipt");
                Assert(plan.ShareOpenError.Text.Contains(label) && !plan.LatestOpenError.IsVisible,
                    "previous copy error described the latest lesson");
                Snapshot(main, "previous-share-open-failed.png");
                ClickButton(folder);
                PumpUntil(() => folder.IsEnabled && plan.ShareOpenError.Text.Contains("副本文件夹"), "share folder failure missing");
                plan.OpenRecordingPath = opened.Add;
                ClickButton(open);
                PumpUntil(() => open.IsEnabled && opened.Count == 3, "share retry did not launch the file");
                Assert(plan.ShareOpenError.Text.Contains("无法打开副本文件夹"), "file success cleared a different action");
                ClickButton(folder);
                PumpUntil(() => folder.IsEnabled && plan.ShareOpenError.Text == "", "folder success kept the error");
                Checks.Add("Verified share file and folder launch failures remain on the previous receipt and clear separately.");
            }
            finally { plan.OpenRecordingPath = launch; }
        }
        Checks.Add("After a failed math export, the Chinese share folder and math original folder resolve independently.");
        search.Clear();
        Idle();
        ClickButton(ExportButton());
        Assert(feedback.Text.Contains("本次导出失败") && feedback.Text.Contains(label) && open.IsVisible &&
            open.ToolTip?.ToString() == copy && AutomationProperties.GetName(open).Contains("上次成功"),
            "failed export replaced the saved copy or attributed it to the latest attempt");
        Snapshot(main, capture + "-share-previous.png");
        Assert(!File.Exists(copy), "unavailable-copy fixture unexpectedly exists");
        foreach (var action in new[] { open, folder })
        {
            ClickButton(action);
            PumpUntil(() => action.IsEnabled && ((TextBlock)plan.FindName("ShareOpenError")).Text.Contains(label),
                "unverified share location was opened or lost its lesson");
        }
        Checks.Add("Share progress, cancellation, preemption, failure, last success and both missing-file actions retain their lesson. Filtered results can locate the original row.");
        Checks.Add("At the compact viewport, saved rows expose a 500 MB share export, show cancellable progress, yield to a new lesson, restore recovery actions after cancellation, and keep the original plus distinct exported copy actions.");
    }

    private static void CheckShareExportWorkerProtocol(Window main, AutoRecordingWindow plan, Func<ListBoxItem> row, Action<string> applySource)
    {
        string video = Path.Combine(_output, "share-protocol-fixture", "input.mp4");
        if (!File.Exists(video)) return;
        string before;
        using (var original = File.OpenRead(video)) before = Convert.ToHexString(SHA256.HashData(original));
        var stages = new ConcurrentQueue<string>();
        plan.ShareExporter = (source, progress, token) =>
            RecordingShareExportClient.ExportAsync(source, new ShareFixtureProgress(stages, progress), token);
        var feedback = (TextBlock)plan.FindName("ShareExportFeedback");
        var open = (Button)plan.FindName("OpenShareCopy");
        var cancel = (Button)plan.FindName("CancelShareExportButton");
        void Start(string source)
        {
            applySource(source);
            var action = FlowElements<Button>(row()).Single(button => Equals(button.Content, "导出分享副本"));
            Assert(action.IsVisible && action.IsEnabled, "the real-worker fixture could not trigger share export");
            action.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            main.UpdateLayout();
        }

        Start(video);
        PumpUntil(() => !cancel.IsVisible, "the share worker did not produce a terminal receipt");
        Assert(open.IsVisible && feedback.Text.Contains("已导出分享副本"), $"the real worker did not report a saved copy: {feedback.Text}");
        string copy = open.ToolTip?.ToString() ?? "";
        long bytes = new FileInfo(copy).Length;
        Assert(copy != video && bytes is > 0 and <= RecordingShareExportClient.MaximumBytes &&
            stages.Distinct().SequenceEqual(["Inspecting", "Copying", "Checking"]),
            "the real worker returned an invalid size, output or stage sequence");
        using (var original = File.OpenRead(video))
            Assert(Convert.ToHexString(SHA256.HashData(original)) == before, "the share worker modified the original video");

        string broken = Path.Combine(Path.GetDirectoryName(video)!, "broken.mp4");
        File.WriteAllText(broken, "invalid media");
        stages.Clear();
        Start(broken);
        PumpUntil(() => !cancel.IsVisible, "the malformed-media worker did not exit");
        Assert(open.IsVisible && open.ToolTip?.ToString() == copy && ((TextBlock)plan.FindName("PreviousShareFeedback")).IsVisible &&
            feedback.Text.Contains("本次导出失败") && stages.Contains("Inspecting"),
            "the failed worker replaced the last successful output or hid its terminal error");
        Checks.Add("The compact WPF control successfully requested an actual short MP4 through the Recorder worker and validated stages, output size and source preservation; its invalid-media failure retained only the last successful copy.");
    }

    private sealed class ShareFixtureProgress(ConcurrentQueue<string> stages, IProgress<RecordingShareProgress> downstream)
        : IProgress<RecordingShareProgress>
    {
        public void Report(RecordingShareProgress value)
        {
            stages.Enqueue(value.Phase);
            downstream.Report(value);
        }
    }
}
