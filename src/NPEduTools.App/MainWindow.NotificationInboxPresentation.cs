using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private const double CompactNotificationWidth = 680;
    private sealed record NotificationPageRequest(string? School, int Offset, Button? Direction);
    private NotificationPageRequest? _pendingNotificationPage;

    // Local to this window, never a Host read receipt. Page changes temporarily have no scope.
    private string? _viewedSchool;
    private readonly Queue<(string Publication, long Revision)> _viewedNotices = new();

    private readonly Dictionary<(string Publication, long Revision), string> _viewedNoticeDetails = new();

    private void RememberViewedNotification(NotificationReaderTarget target, NpepNotice notice)
    {
        if (target.Scope != _viewedSchool) return;
        var key = (target.Summary.PublicationId, target.Summary.Revision);
        // Only keep metadata from an explicit, verified read. Never fetch a body to label a row.
        string source = string.IsNullOrWhiteSpace(notice.Source) ? "学校通知" : notice.Source;
        _viewedNoticeDetails[key] = $"{notice.PublishAt.ToLocalTime():yyyy-MM-dd HH:mm} · {source}";
        if (_viewedNotices.Contains(key)) return;
        _viewedNotices.Enqueue(key);
        if (_viewedNotices.Count > 512) _viewedNoticeDetails.Remove(_viewedNotices.Dequeue());
    }

    private string NotificationRowState(NpepNoticeSummary row)
    {
        if (row.PopupEnabled && !row.Dismissed) return "待处理";
        if (_notificationReaderNotice is { } open && _notificationReaderTarget?.Scope == _inboxScope &&
            open.PublicationId == row.PublicationId && open.Revision == row.Revision) return "阅读中";
        if (row.Dismissed) return "已关闭";
        return _viewedNotices.Contains((row.PublicationId, row.Revision)) ? "已查看" : "未查看";
    }

    private void NotificationRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NpepNoticeSummary row } button)
            PresentNotificationRow(button, row, NotificationRowState(row), NotificationInboxItems.Items.IndexOf(row));
    }

    private void PresentNotificationRow(Button button, NpepNoticeSummary row, string state, int index)
    {
        AutomationProperties.SetItemStatus(button, state);
        var rows = NotificationInboxItems.Items;
        string detail = "";
        if (index >= 0 && rows.Cast<NpepNoticeSummary>().Count(other => other.Title.Trim() == row.Title.Trim()) > 1)
        {
            detail = $"本页第 {index + 1} 条";
            if (_viewedNoticeDetails.TryGetValue((row.PublicationId, row.Revision), out var verified))
                detail += " · " + verified;
        }
        AutomationProperties.SetName(button, detail.Length == 0 ? row.Title : row.Title + "，" + detail);
        if (button.Content is StackPanel panel &&
            panel.Children.OfType<TextBlock>().FirstOrDefault(element => element.Name == "NoticeRowDetail") is { } label)
        {
            label.Text = detail;
            label.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void UpdateNotificationRows()
    {
        int unopened = 0;
        for (int i = 0; i < NotificationInboxItems.Items.Count; i++)
        {
            var row = (NpepNoticeSummary)NotificationInboxItems.Items[i];
            var state = NotificationRowState(row);
            if (state == "未查看") unopened++;
            if (NotificationRowAt(i) is { } button) PresentNotificationRow(button, row, state, i);
        }
        NotificationUnopened.Text = unopened > 0 ? $"本页 {unopened} 条未查看" : "";
    }

    private readonly Button _notificationConnectionEntry = new()
    {
        Content = "查看学校互联", HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(12, 0, 12, 8), MinHeight = 44, Visibility = Visibility.Collapsed
    };

    private void ApplyNotificationInbox(NpepInboxState inbox)
    {
        if (inbox.Connection is "BUSY" or "PAUSED" or "SUSPENDED" or "UNPAIRED" or "DISABLED" or "STOPPED")
        {
            // Older hosts used DISABLED for several unrelated reasons.
            string message = inbox.Connection is "DISABLED" or "STOPPED" ? "暂时无法接收学校通知。" : inbox.Message;
            SetNotificationInboxPage(null, 0, null, null, message, "", showConnection: inbox.Connection != "BUSY");
            return;
        }

        if (inbox.Scope is not { Length: 64 } scope || !scope.All(Uri.IsHexDigit))
        {
            ClearNotificationInbox(0, inbox.Message);
            return;
        }

        bool online = inbox.Connection == "ONLINE";
        bool empty = inbox.Total == 0;
        string status = online
            ? empty ? "当前没有有效通知。" : inbox.Message
            : inbox.Items.Count == 0 ? inbox.Message : $"上次同步的列表，打开时需在线核对。{inbox.Message}";

        if (_inboxOffset > 0 && _inboxOffset >= inbox.Total)
        {
            // A shrinking inbox first returns an out-of-range snapshot, then the actual first page.
            SetNotificationInboxPage(scope, 0, null, null, online && !empty ? "正在加载通知第一页…" : status, "",
                awaitingSelectedPage: !empty);
            return;
        }

        string range = "";
        if (inbox.Items.Count > 0)
        {
            int first = _inboxOffset + 1, last = _inboxOffset + inbox.Items.Count;
            range = online ? $"第 {first}–{last} 条，共 {inbox.Total} 条" : $"缓存列表第 {first}–{last} 条";
        }
        SetNotificationInboxPage(scope, _inboxOffset, inbox.NextOffset, inbox.Items, status, range);
        ObserveNotificationReaderInbox(inbox);
    }

    private void ClearNotificationInbox(int offset, string status) =>
        SetNotificationInboxPage(null, offset, null, null, status, "");

    private void SelectNotificationPage(int offset)
    {
        if (offset == _inboxOffset) return;
        ResetNotificationReader();
        SetNotificationInboxPage(null, offset, null, null, "正在读取通知列表…", "", awaitingSelectedPage: true);
    }

    private void SetNotificationInboxPage(string? scope, int offset, int? next,
        IReadOnlyList<NpepNoticeSummary>? rows, string status, string range, bool awaitingSelectedPage = false, bool showConnection = false)
    {
        if (!showConnection && _notificationConnectionEntry.IsKeyboardFocused) NotificationInboxMessage.Focus();
        _notificationConnectionEntry.Visibility = showConnection ? Visibility.Visible : Visibility.Collapsed;
        var focused = Keyboard.FocusedElement;
        var pending = _pendingNotificationPage;
        bool fromPager = focused == NotificationPrevious || focused == NotificationNext;
        bool receivedPage = !awaitingSelectedPage && pending?.Offset == offset && rows is not null;
        var school = _inboxScope ?? pending?.School;
        var direction = fromPager ? focused as Button : null;
        if (focused == NotificationInboxMessage) direction = pending?.Direction;
        if (scope is not null && scope != school) direction = null;
        _pendingNotificationPage = awaitingSelectedPage ? new(school, offset, direction) : null;
        var focusedRow = (focused as Button)?.Tag as NpepNoticeSummary;
        int focusedIndex = focusedRow is null ? -1 : NotificationInboxItems.Items.IndexOf(focusedRow);
        bool sameScope = scope == _inboxScope;
        bool samePage = sameScope && offset == _inboxOffset;
        if (!samePage)
        {
            _inboxNavigationVersion++;
            if (_notificationReaderTarget is not null && (scope is null || offset != _inboxOffset))
            {
                bool restoreFocus = NotificationReaderPane.IsKeyboardFocusWithin || NotificationReaderBack.IsKeyboardFocused;
                ResetNotificationReader();
                if (restoreFocus) NotificationInboxMessage.Focus();
            }
            else InvalidateNotificationReader("通知列表已更新，请重新选择。");
        }
        bool replaceRows = !sameScope || !NotificationInboxItems.Items.Cast<NpepNoticeSummary>().SequenceEqual(rows ?? []);
        var position = replaceRows && rows is not null
            ? CaptureNotificationPosition(samePage && !receivedPage ? rows : null) : null;
        _inboxScope = scope;
        _inboxNext = next;
        _inboxOffset = offset;
        if (scope is not null && scope != _viewedSchool)
        {
            _viewedSchool = scope;
            _viewedNotices.Clear();
            _viewedNoticeDetails.Clear();
        }
        if (replaceRows)
        {
            NotificationInboxItems.ItemsSource = rows;
            if (NotificationInboxItems.IsVisible) NotificationInboxItems.UpdateLayout();
            UpdateNotificationRows();
            if (_notificationReaderTarget is null) NotificationReaderStatus.Text = NotificationReaderPrompt;
        }
        NotificationInboxMessage.Text = status;
        NotificationPageRange.Text = range;
        NotificationPrevious.IsEnabled = offset > 0;
        NotificationNext.IsEnabled = next is not null;
        NotificationPager.Visibility = offset > 0 || next is not null ? Visibility.Visible : Visibility.Collapsed;

        if (IsActive && awaitingSelectedPage && fromPager)
        {
            NotificationInboxMessage.Focus();
        }
        else if (IsActive && receivedPage && focused == NotificationInboxMessage && direction is not null)
        {
            FocusNotificationPager(direction);
        }
        else if (IsActive && focusedIndex >= 0 && replaceRows)
        {
            // Never transfer a pending keyboard action to the new occupant of the same slot.
            if (!samePage || !FocusNotificationRow(focusedRow!.PublicationId, focusedRow.Revision))
                NotificationInboxMessage.Focus();
        }
        else if (IsActive && ((focused == NotificationPrevious && !NotificationPrevious.IsEnabled) ||
                 (focused == NotificationNext && !NotificationNext.IsEnabled)))
        {
            FocusNotificationPager();
        }

        if (position is { } anchor)
        {
            NotificationListScroll.UpdateLayout();
            FrameworkElement? element = anchor.Row is int index ? NotificationRowAt(index) : NotificationPreviewExpander;
            if (element is null || !element.IsVisible) return;
            double shift = element.TranslatePoint(new Point(), NotificationListScroll).Y - anchor.Top;
            if (Math.Abs(shift) > 0.5)
                NotificationListScroll.ScrollToVerticalOffset(NotificationListScroll.VerticalOffset + shift);
        }
        else if (receivedPage) NotificationListScroll.ScrollToTop();
    }

    // A focused preview can survive a page turn. Rows only carry over within the same school and page.
    private (int? Row, double Top)? CaptureNotificationPosition(IReadOnlyList<NpepNoticeSummary>? incoming)
    {
        var scroll = NotificationListScroll;
        if (!scroll.IsVisible) return null;
        if (NotificationPreviewExpander.IsKeyboardFocusWithin)
        {
            double top = NotificationPreviewExpander.TranslatePoint(new Point(), scroll).Y;
            if (top < scroll.ViewportHeight && top + NotificationPreviewExpander.ActualHeight > 0)
                return (null, top);
        }
        if (incoming is null || scroll.VerticalOffset <= 0.5) return null;
        (int? Row, double Top)? first = null;
        for (int i = 0; i < NotificationInboxItems.Items.Count; i++)
        {
            if (NotificationRowAt(i) is not { Tag: NpepNoticeSummary old } row) continue;
            double top = row.TranslatePoint(new Point(), scroll).Y;
            if (top >= scroll.ViewportHeight || top + row.ActualHeight <= 0) continue;
            for (int j = 0; j < incoming.Count; j++)
            {
                if (incoming[j].PublicationId != old.PublicationId || incoming[j].Revision != old.Revision) continue;
                if (row.IsKeyboardFocusWithin) return (j, top);
                first ??= (j, top);
                break;
            }
        }
        return first;
    }

    private void NotificationFooterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool stack = e.NewSize.Width < 390;
        Grid.SetColumn(NotificationPager, stack ? 0 : 1);
        Grid.SetRow(NotificationPager, stack ? 1 : 0);
        Grid.SetColumnSpan(NotificationPager, stack ? 2 : 1);
        NotificationPageRange.TextAlignment = stack ? TextAlignment.Center : TextAlignment.Left;
    }

    private void FocusNotificationPager(Button? preferred = null)
    {
        if (preferred is { IsEnabled: true } && preferred.Focus()) return;
        if (NotificationPrevious.IsEnabled && NotificationPrevious.Focus()) return;
        if (NotificationNext.IsEnabled && NotificationNext.Focus()) return;
        NotificationInboxMessage.Focus();
    }

    private void RestoreNotificationRowFocus(string scope, long version, NpepNotice notice)
    {
        if (!IsActive || _lifetime.IsCancellationRequested || NotificationPresentationActive ||
            !NotificationInboxItems.IsVisible || version != _inboxNavigationVersion || scope != _inboxScope) return;
        if (!FocusNotificationRow(notice.PublicationId, notice.Revision)) NotificationInboxMessage.Focus();
    }

    private bool FocusNotificationRow(string publicationId, long revision)
    {
        var rows = NotificationInboxItems.Items;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is NpepNoticeSummary row && row.PublicationId == publicationId &&
                row.Revision == revision && FocusNotificationRow(i)) return true;
        return false;
    }

    private Button? NotificationRowAt(int index) =>
        NotificationInboxItems.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter presenter &&
        VisualTreeHelper.GetChildrenCount(presenter) > 0
            ? NotificationInboxItems.ItemTemplate.FindName("NotificationInboxRow", presenter) as Button : null;

    private bool FocusNotificationRow(int index)
    {
        NotificationInboxItems.UpdateLayout();
        return NotificationRowAt(index)?.Focus() == true;
    }

    private void NotificationPreviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < CompactNotificationWidth;
        NotificationPreviewPriority.Width = Math.Min(compact ? 280 : 220, e.NewSize.Width);
        Grid.SetRow(NotificationPreviewButton, compact ? 1 : 0);
        Grid.SetColumn(NotificationPreviewButton, compact ? 0 : 1);
        NotificationPreviewButton.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    private void NotificationInboxInitialized(object? sender, EventArgs e) =>
        UpdateNotificationInboxColors(((Border)sender!).Resources);

    private void NotificationInboxLoaded(object sender, RoutedEventArgs e)
    {
        UpdateNotificationInboxColors(NotificationInboxCard.Resources);
        SystemParameters.StaticPropertyChanged += NotificationInboxSystemSettingsChanged;
    }

    private void NotificationInboxUnloaded(object sender, RoutedEventArgs e) =>
        SystemParameters.StaticPropertyChanged -= NotificationInboxSystemSettingsChanged;

    private void NotificationInboxSystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => UpdateNotificationInboxColors(NotificationInboxCard.Resources));
    }

    private static void UpdateNotificationInboxColors(ResourceDictionary resources)
    {
        foreach (var priority in Enum.GetValues<SchoolNotificationPriority>())
        {
            resources[$"Notification{priority}Brush"] = SystemParameters.HighContrast
                ? SystemColors.WindowTextBrush
                : (Brush)new BrushConverter().ConvertFromString(SchoolNotificationStyle.For(priority).Background)!;
        }
    }

    private void NotificationPreviousClicked(object sender, RoutedEventArgs e) => SelectNotificationPage(Math.Max(0, _inboxOffset - 10));
    private void NotificationNextClicked(object sender, RoutedEventArgs e) { if (_inboxNext is { } offset) SelectNotificationPage(offset); }
}
