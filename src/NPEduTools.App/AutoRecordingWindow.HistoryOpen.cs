using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private readonly record struct OpenSource(Guid? Session, string? Video, string? Recovery);
    [Flags]
    private enum OpenFailure { None = 0, File = 1, Folder = 2 }

    // Keep failures for the Host snapshot, independent of the current search and filter.
    private readonly Dictionary<OpenSource, OpenFailure> _historyFailures = [];
    private OpenSource _latestSource;
    private OpenFailure _latestFailure;
    private int _latestOpenRequest;
    private OpenFailure _shareFailure;

    private static OpenSource HistorySource(RecordingExecution entry)
    {
        if (entry.Phase == "Recorded" && !string.IsNullOrWhiteSpace(entry.OutputFile))
            return new(entry.SessionId, entry.OutputFile, null);
        return new(entry.SessionId, null, string.IsNullOrWhiteSpace(entry.RecoveryDirectory) ? null : entry.RecoveryDirectory);
    }

    private void PruneHistoryOpenErrors()
    {
        foreach (var source in _historyFailures.Keys.ToArray())
            if (source.Session is not { } id || !HasUniqueLesson(id) || !_recordRows.Any(e => HistorySource(e) == source))
                _historyFailures.Remove(source);
    }

    private ExecutionRow HistoryRow(RecordingExecution entry)
    {
        var source = HistorySource(entry);
        return new(HistoryLabel(entry), PhaseLabel(entry), entry.Reason, source.Video, source.Recovery,
            CanOfferRecovery(entry) ? entry : null, CanOfferShareExport(entry) ? entry.SessionId : null,
            CanOfferRecheck(entry) ? entry.SessionId : null, entry.SessionId)
        {
            OpenError = OpenMessage(_historyFailures.GetValueOrDefault(source), source.Video is null,
                $"{entry.Subject} {entry.Start:HH:mm} 的")
        };
    }

    private static string OpenMessage(OpenFailure failure, bool parts, string lesson = "", bool share = false)
    {
        if (failure == OpenFailure.None) return "";
        string target = (failure, share) switch
        {
            (OpenFailure.File, true) => "分享副本",
            (OpenFailure.Folder, true) => "副本文件夹",
            (_, true) => "分享副本和副本文件夹",
            (OpenFailure.File, _) => "原视频",
            (OpenFailure.Folder, _) => parts ? "保留片段" : "原视频文件夹",
            _ => "原视频和原视频文件夹"
        };
        return $"无法打开{lesson}{target}。请检查保存位置。";
    }

    private bool TryOpenRecordingPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { OpenRecordingPath(path); return true; }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or
            UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        { return false; }
    }

    private OpenFailure OpenPath(string? path, bool folder, OpenFailure previous)
    {
        var action = folder ? OpenFailure.Folder : OpenFailure.File;
        return TryOpenRecordingPath(path) ? previous & ~action : previous | action;
    }

    private void OpenRecordVideoClicked(object sender, RoutedEventArgs e) => OpenHistoryAction(sender, folder: false);
    private void OpenRecordFolderClicked(object sender, RoutedEventArgs e) => OpenHistoryAction(sender, folder: true);

    private void OpenHistoryAction(object sender, bool folder)
    {
        if (_shutdown || sender is not Button { DataContext: ExecutionRow { Session: { } id } row }) return;
        var item = _historyItems.FirstOrDefault(i => ReferenceEquals(i.Display, row));
        if (item is null) return;
        var source = new OpenSource(id, row.Video, row.Recovery);
        var failure = OpenPath(folder ? row.Folder : row.Video, folder, _historyFailures.GetValueOrDefault(source));
        if (_shutdown || !_historyItems.Contains(item) || item.Session != id ||
            item.Display.Video != row.Video || item.Display.Recovery != row.Recovery) return;
        // Legacy or duplicated IDs can still open their visible file, but cannot carry errors across snapshots.
        if (!HasUniqueLesson(id))
        {
            item.Update(row with { OpenError = OpenMessage(failure, row.Video is null) });
            return;
        }
        if (failure == OpenFailure.None) _historyFailures.Remove(source);
        else _historyFailures[source] = failure;
        item.Update(HistoryRow(_recordRows.First(entry => entry.SessionId == id)));
    }

    private void RefreshLatestOpenError(RecordingState state, ExecutionRow row)
    {
        var source = new OpenSource(state.Control?.SessionId, row.Video, row.Recovery);
        if (source != _latestSource)
        {
            _latestOpenRequest++;
            _latestFailure = OpenFailure.None;
        }
        _latestSource = source;
        LatestOpenError.Text = OpenMessage(_latestFailure, row.Video is null);
    }

    private void OpenLatestClicked(object sender, RoutedEventArgs e)
    {
        var current = _selectedRecording ?? _realRecording.State;
        var result = LatestResult(current);
        if (_shutdown || _latestSource != new OpenSource(current.Control?.SessionId, result.Video, result.Recovery)) return;
        int request = ++_latestOpenRequest;
        bool folder = sender == OpenLatestFolder;
        var failure = OpenPath(folder ? result.Folder : result.Video, folder, _latestFailure);
        if (request != _latestOpenRequest || _shutdown) return;
        _latestFailure = failure;
        LatestOpenError.Text = OpenMessage(failure, result.Video is null);
    }
}
