using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private sealed record NotificationReaderTarget(string Scope, long NavigationVersion, NpepNoticeSummary Summary, double ListOffset);
    private NotificationReaderTarget? _notificationReaderTarget;
    private NpepNotice? _notificationReaderNotice;
    private CancellationTokenSource? _notificationReaderRead;
    private double _notificationConnectionOffset;
    private double? _notificationHomeOffset;
    private enum ReaderPause { None, WaitingForList, ListUnavailable, ReadyToRetry, RequestFailed }
    private ReaderPause _readerPause;
    private bool HasActiveReader => _notificationReaderTarget is not null &&
        (_notificationReaderRead is not null || _notificationReaderNotice is not null || _readerPause != ReaderPause.None);
    private const string ReaderUpdated = "这条通知已有新版本，请从列表重新选择。";
    private const string ReaderUnavailable = "暂时无法在线核对这条通知。";
    private const string ReaderRetryReady = "列表已同步，重试可重新核对正文。";

    private void InitializeNotificationWorkspace()
    {
        _notificationConnectionEntry.SetResourceReference(StyleProperty, "TeacherQuiet");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_notificationConnectionEntry, "NotificationConnectionEntry");
        _notificationConnectionEntry.Click += (_, _) =>
        {
            _notificationHomeOffset = null;
            LeaveNotificationWorkspace();
            SettingsScroll.ScrollToTop();
            SettingsHeading.Focus();
        };
        ((StackPanel)NotificationInboxMessage.Parent).Children.Add(_notificationConnectionEntry);
        NotificationWorkspace.IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) return;
            _inboxNavigationVersion++;
            ResetNotificationReader();
        };
        NotificationWorkspace.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_notificationReaderTarget is null) LeaveNotificationWorkspace();
            else ReturnToNotificationList();
            e.Handled = true;
        };
        SizeChanged += (_, _) =>
        {
            if (NotificationWorkspace.IsVisible) LayoutNotificationWorkspace(NotificationWorkspace.ActualWidth);
        };
    }

    private void NotificationWorkspaceEntryClicked(object sender, RoutedEventArgs e)
    {
        if (!NotificationWorkspaceEntry.IsVisible || !NotificationWorkspaceEntry.IsEnabled) return;
        OpenNotificationWorkspace(null);
        // The school section was already active, so its selection did not change.
        QueueNavigationReveal();
    }

    private void HomeNotificationsClicked(object sender, RoutedEventArgs e)
    {
        if (!HomeNotifications.IsVisible || !HomeNotifications.IsEnabled) return;
        double offset = HomePage.VerticalOffset;
        SetSettingsCategory("Npep", refresh: false);
        SelectPage(true);
        OpenNotificationWorkspace(offset);
    }

    private void OpenNotificationWorkspace(double? homeOffset)
    {
        _notificationHomeOffset = homeOffset;
        NotificationWorkspaceBack.Content = homeOffset.HasValue ? "← 返回主页" : "← 返回学校互联";
        _notificationConnectionOffset = SettingsScroll.VerticalOffset;
        SettingsScroll.Visibility = Visibility.Collapsed;
        NotificationWorkspace.Visibility = Visibility.Visible;
        UpdateSettingsNavigation();
        LayoutNotificationWorkspace(NotificationWorkspace.ActualWidth);
        NotificationInboxMessage.Focus();
    }

    private void HideNotificationWorkspace()
    {
        _notificationHomeOffset = null;
        NotificationWorkspace.Visibility = Visibility.Collapsed;
        SettingsScroll.Visibility = Visibility.Visible;
    }

    private void NotificationWorkspaceBackClicked(object sender, RoutedEventArgs e) => LeaveNotificationWorkspace();

    private void LeaveNotificationWorkspace()
    {
        if (_notificationHomeOffset is { } offset)
        {
            SelectPage(false);
            HomePage.ScrollToVerticalOffset(offset);
            HomePage.UpdateLayout();
            if (!HomeNotifications.Focus()) HomeNav.Focus();
            return;
        }
        HideNotificationWorkspace();
        UpdateSettingsNavigation();
        SettingsScroll.ScrollToVerticalOffset(_notificationConnectionOffset);
        if (!NotificationWorkspaceEntry.Focus()) SettingsHeading.Focus();
    }

    private void NotificationReaderBackClicked(object sender, RoutedEventArgs e) => ReturnToNotificationList();

    private void NotificationWorkspaceSizeChanged(object sender, SizeChangedEventArgs e) =>
        LayoutNotificationWorkspace(e.NewSize.Width);

    private void LayoutNotificationWorkspace(double width)
    {
        if (NotificationReaderLayout is null || NotificationReaderPane is null || NotificationListPane is null) return;
        bool wide = ActualWidth >= 900 && width >= 770;
        bool detailOpen = _notificationReaderTarget is not null;
        bool focusDetail = !wide && detailOpen && NotificationListPane.IsKeyboardFocusWithin;
        bool leavingNarrowBack = wide && NotificationReaderBack.IsKeyboardFocused;
        NotificationReaderLayout.ColumnDefinitions[0].Width = wide ? new(3, GridUnitType.Star) : new(1, GridUnitType.Star);
        NotificationReaderLayout.ColumnDefinitions[1].Width = wide ? new(5, GridUnitType.Star) : new(0);
        Grid.SetColumn(NotificationReaderPane, wide ? 1 : 0);
        NotificationReaderPane.Margin = wide ? new(14, 0, 0, 0) : new(0);
        NotificationReaderPane.Visibility = wide || detailOpen ? Visibility.Visible : Visibility.Collapsed;
        NotificationListPane.Visibility = wide || !detailOpen ? Visibility.Visible : Visibility.Collapsed;
        NotificationReaderBack.Visibility = !wide && detailOpen ? Visibility.Visible : Visibility.Collapsed;
        NotificationWorkspaceBack.Visibility = wide || !detailOpen ? Visibility.Visible : Visibility.Collapsed;
        if (IsActive && (focusDetail || leavingNarrowBack))
        {
            // On first open the collapsed ScrollViewer has not arranged its article yet.
            NotificationReaderPane.UpdateLayout();
            FocusNotificationReader();
        }
    }

    private void FocusNotificationReader()
    {
        if (_notificationReaderNotice is not null && _notificationPosition is not null) NotificationReaderScroll.Focus();
        else if (_notificationReaderNotice is not null) NotificationReaderTitle.Focus();
        else if (NotificationReaderRetry.IsVisible) NotificationReaderRetry.Focus();
        else NotificationReaderStatus.Focus();
    }

    private async Task OpenNotificationReaderAsync(string scope, NpepNoticeSummary summary)
    {
        if (!NotificationWorkspace.IsVisible) return;
        var current = _notificationReaderTarget;
        bool sameSelection = current is not null && current.Scope == scope &&
            current.NavigationVersion == _inboxNavigationVersion &&
            current.Summary.PublicationId == summary.PublicationId && current.Summary.Revision == summary.Revision;
        if (sameSelection && _notificationReaderRead is not null) return;
        if (sameSelection && _notificationReaderNotice is not null)
        {
            // Reverify without tearing down the article that is already on screen.
            await ReadNotificationBodyAsync(current!, initial: false);
            return;
        }
        CancelNotificationReaderRead();
        var target = new NotificationReaderTarget(scope, _inboxNavigationVersion, summary, NotificationListScroll.VerticalOffset);
        if (!sameSelection) ClearNotificationPosition();
        _notificationReaderTarget = target;
        _notificationReaderNotice = null;
        _readerPause = ReaderPause.None;
        SetNotificationReaderText("正在核对通知…");
        LayoutNotificationWorkspace(NotificationWorkspace.ActualWidth);
        NotificationReaderScroll.ScrollToTop();
        await ReadNotificationBodyAsync(target, initial: true);
    }

    private async void NotificationReaderRetryClicked(object sender, RoutedEventArgs e)
    {
        if (!NotificationReaderRetry.IsVisible || _notificationReaderRead is not null ||
            _notificationReaderTarget is not { } target) return;
        if (!CheckReaderSelection(target)) return;
        _readerPause = ReaderPause.None;
        SetNotificationReaderText("正在核对通知…");
        NotificationReaderStatus.Focus();
        await ReadNotificationBodyAsync(target, initial: true);
    }

    private NpepNoticeSummary? ReaderRow(NotificationReaderTarget target) =>
        NotificationInboxItems.Items.Cast<NpepNoticeSummary>()
            .FirstOrDefault(item => item.PublicationId == target.Summary.PublicationId);

    private static bool CanReadInline(NotificationReaderTarget target, NpepNoticeSummary? row) =>
        row is not null && row.Revision == target.Summary.Revision && (!row.PopupEnabled || row.Dismissed);

    private bool CheckReaderSelection(NotificationReaderTarget target)
    {
        if (target.Scope != _inboxScope || target.NavigationVersion != _inboxNavigationVersion)
        {
            InvalidateNotificationReader("通知列表已更新，请重新选择。");
            return false;
        }
        // Polls contain one page, not the complete set of publications.
        var row = ReaderRow(target);
        if (CanReadInline(target, row)) return true;
        if (row is null) InvalidateNotificationReader("列表已更新，这条通知不在当前页。");
        else if (row.Revision > target.Summary.Revision) InvalidateNotificationReader(ReaderUpdated);
        else InvalidateNotificationReader("请从列表重新选择这条通知。");
        return false;
    }

    private async Task ReadNotificationBodyAsync(NotificationReaderTarget target, bool initial)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _notificationReaderRead = deadline;
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        bool StillCurrent() => ReferenceEquals(_notificationReaderRead, deadline) &&
            ReferenceEquals(_notificationReaderTarget, target) && NotificationWorkspace.IsVisible &&
            target.Scope == _inboxScope && target.NavigationVersion == _inboxNavigationVersion && !_lifetime.IsCancellationRequested;
        try
        {
            var summary = target.Summary;
            var command = new NpepNotificationCommand("get", target.Scope, summary.PublicationId, summary.Revision);
            var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "npep.notifications", Notification: command);
            var response = await HostClient.RequestAsync(_pipe, request, deadline.Token);
            if (!StillCurrent()) return;
            if (!CheckReaderSelection(target)) return;
            if (response.Inbox is { } reply && (reply.Scope != target.Scope || reply.Connection == "DISABLED"))
            {
                InvalidateNotificationReader("通知列表已更新，请重新选择。");
                return;
            }
            if (response is not { Outcome: "Succeeded", Inbox: { Connection: "ONLINE", CanPresent: true } verified })
            {
                PauseNotificationReader(ReaderPause.RequestFailed);
                return;
            }
            if (VerifiedNotice(response, target.Scope, summary.PublicationId, summary.Revision) is not { } notice)
            {
                bool newer = verified.Items.Any(row => row.PublicationId == summary.PublicationId &&
                    row.Revision > summary.Revision);
                InvalidateNotificationReader(newer ? ReaderUpdated : "未找到这个版本的通知，请返回列表查看。");
                return;
            }
            if (!initial && notice == _notificationReaderNotice) return;
            // The status collapses on success. Check focus before changing its visibility.
            bool focusReader = initial && IsActive && (NotificationReaderStatus.IsKeyboardFocused ||
                Keyboard.FocusedElement is Button { Tag: NpepNoticeSummary row } &&
                row.PublicationId == summary.PublicationId && row.Revision == summary.Revision);
            if (_notificationReaderNotice is { } previous && previous.Content != notice.Content)
                ClearNotificationPosition();
            _notificationReaderNotice = notice;
            if (initial) RememberViewedNotification(target, notice);
            SetNotificationReaderText("", notice, summary);
            if (focusReader) FocusNotificationReader();
            if (_notificationPosition is not null)
            {
                NotificationReaderScroll.UpdateLayout();
                RestoreNotificationPosition();
            }
        }
        catch (Exception error) when (IsManagementError(error))
        {
            if (StillCurrent()) PauseNotificationReader(ReaderPause.RequestFailed);
        }
        finally
        {
            if (ReferenceEquals(_notificationReaderRead, deadline)) _notificationReaderRead = null;
        }
    }

    private void ObserveNotificationReaderInbox(NpepInboxState inbox)
    {
        if (!HasActiveReader || _notificationReaderTarget is not { } target) return;
        if (inbox.Connection != "ONLINE" || !inbox.CanPresent)
        {
            PauseNotificationReader(ReaderPause.ListUnavailable);
            return;
        }
        if (!CheckReaderSelection(target)) return;
        // A successful list poll does not verify the body or resolve a failed get.
        if (_readerPause is ReaderPause.ListUnavailable or ReaderPause.WaitingForList)
            InvalidateNotificationReader(ReaderRetryReady, ReaderPause.ReadyToRetry);
        if (_readerPause != ReaderPause.None) return;
        if (_notificationReaderRead is null) _ = ReadNotificationBodyAsync(target, initial: false);
    }

    private void PauseNotificationReader(ReaderPause reason)
    {
        // A stale page cannot establish that a publication moved or was revised.
        if (reason == ReaderPause.ListUnavailable && _notificationReaderTarget is { } target &&
            !CanReadInline(target, ReaderRow(target))) reason = ReaderPause.WaitingForList;
        if (_readerPause == reason) return;
        InvalidateNotificationReader(reason switch
        {
            ReaderPause.RequestFailed => "暂时无法在线核对正文，请稍后重试。",
            ReaderPause.WaitingForList => "正在等待通知列表重新同步。",
            _ => ReaderUnavailable
        }, reason);
    }

    private void InvalidateNotificationReader(string message, ReaderPause pause = ReaderPause.None)
    {
        if (_notificationReaderTarget is null) return;
        CancelNotificationReaderRead();
        if (_notificationReaderTarget.Scope == _viewedSchool)
            _viewedNoticeDetails.Remove((_notificationReaderTarget.Summary.PublicationId, _notificationReaderTarget.Summary.Revision));
        _notificationReaderNotice = null;
        bool restoreFocus = IsActive && NotificationReaderPane.IsKeyboardFocusWithin;
        _readerPause = pause;
        _restoringReaderOffset = null;
        if (pause == ReaderPause.None) ClearNotificationPosition();
        SetNotificationReaderText(message);
        NotificationReaderScroll.ScrollToTop();
        if (restoreFocus) FocusNotificationReader();
    }

    private void ReturnToNotificationList()
    {
        var target = _notificationReaderTarget;
        ResetNotificationReader();
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsActive || !NotificationWorkspace.IsVisible || _notificationReaderTarget is not null) return;
            if (target is not null && target.Scope == _inboxScope && target.NavigationVersion == _inboxNavigationVersion)
            {
                NotificationListScroll.ScrollToVerticalOffset(target.ListOffset);
                NotificationListScroll.UpdateLayout();
                if (FocusNotificationRow(target.Summary.PublicationId, target.Summary.Revision)) return;
            }
            NotificationInboxMessage.Focus();
        }, DispatcherPriority.Input);
    }

    private string NotificationReaderPrompt => NotificationInboxItems.Items.Count == 0
        ? "暂无可查看的通知" : "从左侧选择通知，查看完整内容";

    private void ResetNotificationReader()
    {
        CancelNotificationReaderRead();
        ClearNotificationPosition();
        _notificationReaderTarget = null;
        _readerPause = ReaderPause.None;
        _notificationReaderNotice = null;
        SetNotificationReaderText(NotificationReaderPrompt);
        LayoutNotificationWorkspace(NotificationWorkspace.ActualWidth);
    }

    private void CancelNotificationReaderRead()
    {
        var old = _notificationReaderRead;
        _notificationReaderRead = null;
        old?.Cancel();
    }

    private void SetNotificationReaderText(string status, NpepNotice? notice = null, NpepNoticeSummary? summary = null)
    {
        NotificationReaderRetry.Visibility = _readerPause is ReaderPause.None or ReaderPause.WaitingForList
            ? Visibility.Collapsed : Visibility.Visible;
        NotificationReaderStatus.Text = status;
        NotificationEmptyIcon.Visibility = notice is null ? Visibility.Visible : Visibility.Collapsed;
        NotificationReaderDivider.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
        NotificationReaderArticle.VerticalAlignment = notice is null ? VerticalAlignment.Center : VerticalAlignment.Top;
        UpdateNotificationRows();
        NotificationReaderTitle.Text = notice is null ? "" : string.IsNullOrWhiteSpace(notice.Title) ? "学校通知" : notice.Title;
        NotificationReaderBody.Text = notice is null ? "" : string.IsNullOrWhiteSpace(notice.Content) ? "（此通知没有正文）" : notice.Content;
        NotificationReaderMeta.Text = notice is null ? "" :
            $"{(string.IsNullOrWhiteSpace(notice.Source) ? "学校通知" : notice.Source)} · {notice.PublishAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}\n{summary?.DisplayLabel}";
        if (notice is null) NotificationText.UpdateProgress(NotificationReaderScroll, NotificationProgress, false);
    }
}
