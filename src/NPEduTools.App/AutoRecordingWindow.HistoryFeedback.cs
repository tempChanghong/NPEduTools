using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed record Lesson(Guid Session, string Label);
    private readonly DispatcherTimer _recheckWait = new() { Interval = TimeSpan.FromSeconds(15) };
    private Lesson? _recheck;
    private Guid? _confirmedSession;
    private bool _sendingRecheck;
    private bool RecheckBusy => _sendingRecheck || _recheckWait.IsEnabled;

    private static void ShowLessonFeedback(TextBlock block, Lesson lesson, string message, string brush)
    {
        string text = $"{lesson.Label} · {message}";
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        if (block.Text == text) return;
        block.Text = text;
        if (block.IsVisible) block.BringIntoView();
        AutomationProperties.SetName(block, text);
        UIElementAutomationPeer.FromElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void BindLocator(Button button, Lesson lesson)
    {
        button.Tag = lesson.Session;
        AutomationProperties.SetName(button, "定位录课记录，" + lesson.Label);
        RefreshLocator(button);
    }

    private void RefreshHistoryFeedback()
    {
        // Search only changes the visible rows. A newer Host snapshot can retire a confirmation.
        if (_confirmedSession is { } session && !_recordRows.Any(entry => entry.SessionId == session &&
            entry.Phase == "Recorded" && !string.IsNullOrWhiteSpace(entry.OutputFile)))
        {
            _confirmedSession = null;
            RecheckFeedback.Text = "";
            AutomationProperties.SetName(RecheckFeedback, "");
            LocateRecheck.Tag = null;
        }
        RefreshLocator(LocateShare);
        RefreshLocator(LocatePreviousShare);
        RefreshLocator(LocateRecovery);
        RefreshRecoveryFolder();
        RefreshLocator(LocateRecheck);
    }

    private void RefreshLocator(Button button)
    {
        bool duplicate = button == LocatePreviousShare && Equals(button.Tag, LocateShare.Tag);
        button.Visibility = !duplicate && button.Tag is Guid id && HasUniqueLesson(id) &&
            !_historyItems.Any(row => row.Session == id)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool HasUniqueLesson(Guid id) => id != Guid.Empty && _recordRows.Count(entry => entry.SessionId == id) == 1;

    private void LocateLessonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid session } || !HasUniqueLesson(session)) return;
        RecordFilter.SelectedIndex = 0;
        RecordSearch.Clear();
        var row = _historyItems.FirstOrDefault(item => item.Session == session);
        if (row is null) return;
        RealEvents.SelectedItem = row;
        RealEvents.ScrollIntoView(row);
        RealEvents.UpdateLayout();
        (RealEvents.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
    }

    private async void RecheckExecutionClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || RecheckBusy || !_realRecording.StateAvailable || !_realRecording.AutomaticAvailable ||
            sender is not FrameworkElement { DataContext: ExecutionRow row } || row.RecheckSession is not { } session) return;
        var target = new Lesson(session, row.TimeAndSubject);
        _confirmedSession = null;
        _recheck = target;
        BindLocator(LocateRecheck, target);
        if (!_recordRows.Any(entry => entry.SessionId == session && CanOfferRecheck(entry)))
        {
            CompleteRecheck("记录已更新，请查看最新结果。");
            return;
        }

        _sendingRecheck = true;
        UpdateMediaActionAvailability();
        ShowLessonFeedback(RecheckFeedback, target, "正在请求检查保存位置…", "SettingsSecondaryText");
        RecheckFeedback.BringIntoView();
        try
        {
            bool accepted = await _realRecording.RecheckExecutionAsync(session);
            if (_shutdown) return;
            // Apply publishes the reply before the await returns. Its history may already be final.
            if (!accepted) CompleteRecheck("尚未核实保存结果，请重试。");
            else if (!ResolveRecheck())
            {
                _recheckWait.Start();
                ShowLessonFeedback(RecheckFeedback, target, "正在检查保存位置…", "SettingsSecondaryText");
            }
        }
        catch (OperationCanceledException) { if (!_shutdown) CompleteRecheck("已取消检查保存位置。"); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            if (!_shutdown && !ResolveRecheck()) CompleteRecheck(error.Message);
        }
        finally
        {
            _sendingRecheck = false;
            if (!_shutdown) UpdateMediaActionAvailability();
        }
    }

    private bool ResolveRecheck()
    {
        if (_recheck is not { } target) return true;
        var entry = _recordRows.FirstOrDefault(item => item.SessionId == target.Session);
        if (!_realRecording.AutomaticAvailable || !_realRecording.StateAvailable)
        {
            CompleteRecheck("后台连接中断，保存结果尚未核实。", follow: true);
        }
        else if (entry is null)
            CompleteRecheck("已移出最近记录，保存结果尚未核实。");
        else if (entry.Phase == "Recorded" && !string.IsNullOrWhiteSpace(entry.OutputFile))
            CompleteRecheck("已确认保存。", success: true);
        else if (entry.Phase == "Recorded")
            CompleteRecheck("未收到视频位置，保存结果尚未核实。");
        else if (!CanOfferRecheck(entry))
            CompleteRecheck(PhaseLabel(entry) + " · " + entry.Reason);
        else
        {
            if (!_sendingRecheck && !_recheckWait.IsEnabled)
                ShowLessonFeedback(RecheckFeedback, target, "保存结果尚未核实，可重新检查保存位置。", "TeacherWarningBrush");
            return false;
        }
        return true;
    }

    private void RecheckTimedOut(object? sender, EventArgs args)
    {
        if (!_shutdown && _recheckWait.IsEnabled && !ResolveRecheck())
            CompleteRecheck("保存结果尚未核实，可重新检查保存位置。", follow: true);
    }

    private void CompleteRecheck(string message, bool success = false, bool follow = false)
    {
        bool waiting = _recheckWait.IsEnabled;
        _recheckWait.Stop();
        if (_recheck is not { } target) return;
        ShowLessonFeedback(RecheckFeedback, target, message, success ? "TeacherSuccessBrush" : "TeacherWarningBrush");
        // A late confirmation may still arrive, but never replay a request or replace another lesson's result.
        if (success) _confirmedSession = target.Session;
        if (!follow) _recheck = null;
        if (waiting) UpdateMediaActionAvailability();
    }
}
