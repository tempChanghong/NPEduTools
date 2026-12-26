using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private SchoolNotificationWindow? _schoolNotification;
    private NpepNotice? _shownNotice;
    private string? _shownScope, _inboxScope;
    private int _inboxOffset;
    private int? _inboxNext;
    private long _inboxNavigationVersion;
    private bool _notificationReading, _notificationOpening;
    private long _lastNotificationRead;

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseDesktop(IntPtr desktop);
    private static bool NotificationDesktopAvailable()
    {
        if (!Environment.UserInteractive) return false;
        var desktop = OpenInputDesktop(0, false, 0x0100);
        if (desktop == IntPtr.Zero) return false;
        CloseDesktop(desktop); return true;
    }

    private Task<HostResponse> NotificationRequestAsync(NpepNotificationCommand command) =>
        ManagementRequestAsync(new(Protocol.Version, Guid.NewGuid(), "npep.notifications", Notification: command));

    private static NpepNotice? VerifiedNotice(HostResponse reply, string? scope, string publicationId, long revision) =>
        reply.Outcome == "Succeeded" && scope is not null &&
        reply.Inbox is { Connection: "ONLINE", CanPresent: true, Current: { } current } inbox && inbox.Scope == scope &&
        current.PublicationId == publicationId && current.Revision == revision ? current : null;

    private async Task NotificationPollAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            // Yield the window and its backdrop without sending a dismissed receipt.
            if (NPEduTools.Core.RuntimeOperationFile.PriorityRequested)
            {
                _schoolNotification?.Shutdown();
                _notificationPreview?.Shutdown();
            }
            if (!_notificationReading)
            {
                _notificationReading = true;
                var navigationVersion = _inboxNavigationVersion;
                try
                {
                    var reply = await NotificationRequestAsync(new("poll", Offset: _inboxOffset));
                    if (reply.Inbox is not { } inbox)
                    {
                        if (navigationVersion == _inboxNavigationVersion)
                            ClearNotificationInbox(0, "请更新并重启后台以接收学校通知。");
                        InvalidateUnverifiedNotification();
                    }
                    else
                    {
                        // A page selected while this request was pending owns the list UI.
                        // Keep verifying any shown notice even when these page rows are obsolete.
                        if (navigationVersion == _inboxNavigationVersion)
                        {
                            ApplyNotificationInbox(inbox);
                            navigationVersion = _inboxNavigationVersion;
                        }
                        if (reply.Outcome == "Succeeded") await RefreshSchoolNotificationAsync(inbox);
                        else InvalidateUnverifiedNotification();
                    }
                }
                catch (Exception error) when (IsManagementError(error))
                {
                    if (navigationVersion == _inboxNavigationVersion)
                    {
                        const string unavailable = "通知后台暂不可用，正在重试。";
                        if (HasActiveReader)
                        {
                            NotificationInboxMessage.Text = unavailable;
                            PauseNotificationReader(ReaderPause.ListUnavailable);
                        }
                        else ClearNotificationInbox(0, unavailable);
                    }
                    InvalidateUnverifiedNotification();
                }
                finally { _notificationReading = false; }
            }
            try { await Task.Delay(1000, _lifetime.Token); } catch (OperationCanceledException) { break; }
        }
        _schoolNotification?.PauseVerification("学校互联后台已停止。请重新启动 NPEduTools 后再核对通知。");
        InvalidateNotificationReader("学校互联后台已停止，正文已隐藏。");
    }

    internal async Task RefreshSchoolNotificationAsync(NpepInboxState inbox)
    {
        bool bodyVerified = true;
        var previous = _schoolNotification;
        if (previous is not null && _shownNotice is { } shown &&
            (!previous.Invalidated || previous.AwaitingVerification || inbox.Scope != _shownScope))
            bodyVerified = await VerifySchoolNotificationAsync(previous, _shownScope, shown);

        if (inbox is { Scope: { Length: 64 } scope, Connection: "ONLINE", CanPresent: true,
                Current: { PopupEnabled: true } candidate } && scope.All(Uri.IsHexDigit) && ReferenceEquals(previous, _schoolNotification) &&
            (previous is null || CanReplaceNotification(previous, scope, candidate)) && NotificationDesktopAvailable())
            await ShowSchoolNotificationAsync(scope, candidate.PublicationId, candidate.Revision);
        // A readable list alone does not verify the body of an already displayed notice.
        if (bodyVerified) _lastNotificationRead = Stopwatch.GetTimestamp();
    }

    private async Task<bool> VerifySchoolNotificationAsync(SchoolNotificationWindow window, string? scope, NpepNotice notice)
    {
        bool StillCurrent() => ReferenceEquals(_schoolNotification, window) &&
            ReferenceEquals(_shownNotice, notice) && _shownScope == scope;
        try
        {
            var current = await NotificationRequestAsync(new("get", scope, notice.PublicationId, notice.Revision));
            if (!StillCurrent()) return false;
            if (current is { Outcome: "Succeeded", Inbox: { Connection: "ONLINE", CanPresent: true,
                    Scope: { Length: 64 } activeScope } } && activeScope.All(Uri.IsHexDigit) && activeScope != scope)
            {
                // A changed binding retires the old school's window. Only a later poll may open a new one.
                window.Shutdown();
                return false;
            }
            if (VerifiedNotice(current, scope, notice.PublicationId, notice.Revision) == notice)
            {
                window.ResumeVerifiedNotice();
                return true;
            }
            if (current is { Outcome: "Succeeded", Inbox: { Connection: "ONLINE", CanPresent: true, Current: null } verified }
                && scope is not null && verified.Scope == scope)
            {
                window.InvalidateNotice("学校当前的通知列表中已没有此版本。请关闭窗口，查看最新通知。");
                return true;
            }
            window.PauseVerification();
            return false;
        }
        catch (Exception error) when (IsManagementError(error) && !StillCurrent())
        {
            // A closed window's reply cannot invalidate its replacement or renew its deadline.
            return false;
        }
    }

    private void InvalidateUnverifiedNotification()
    {
        if (Stopwatch.GetElapsedTime(_lastNotificationRead).TotalSeconds > 60)
            _schoolNotification?.PauseVerification();
    }

    private bool CanReplaceNotification(SchoolNotificationWindow previous, string scope, NpepNotice candidate)
    {
        return ReferenceEquals(previous, _schoolNotification) && previous is { Invalidated: true, AwaitingVerification: false }
            && _shownScope == scope && _shownNotice is { } shown && candidate is { Priority: "URGENT", PopupEnabled: true }
            && (shown.PublicationId != candidate.PublicationId || shown.Revision != candidate.Revision);
    }

    private async Task ShowSchoolNotificationAsync(string scope, string publicationId, long revision, long? inboxVersion = null)
    {
        var previous = _schoolNotification;
        if (_notificationOpening || _notificationPreview is not null || _lifetime.IsCancellationRequested ||
            previous is not null && (inboxVersion.HasValue || !previous.Invalidated || previous.AwaitingVerification || _shownScope != scope)) return;
        _notificationOpening = true;
        IDisposable? reservation = null;
        try
        {
            // Hold through the visible window, not merely through Show(). A switch defers
            // presentation only; inbox polling and delivery continue for every priority.
            reservation = NPEduTools.Core.RuntimeOperationFile.TryAcquire(false);
            if (reservation is null)
            {
                if (inboxVersion.HasValue) NotificationInboxMessage.Text = "正在切换运行环境，请稍后重新打开通知。";
                return;
            }
            // The first click and automatic delivery share one reservation and one exact-version read.
            var check = await NotificationRequestAsync(new("get", scope, publicationId, revision));
            if (_lifetime.IsCancellationRequested || NPEduTools.Core.RuntimeOperationFile.PriorityRequested ||
                inboxVersion.HasValue && (inboxVersion != _inboxNavigationVersion || scope != _inboxScope)) return;
            if (VerifiedNotice(check, scope, publicationId, revision) is not { } notice)
            {
                if (inboxVersion.HasValue) NotificationInboxMessage.Text = "通知已变化或尚未完成在线核对，请等待刷新。";
                return;
            }
            if (!ReferenceEquals(previous, _schoolNotification) || !NotificationDesktopAvailable() || !notice.PopupEnabled ||
                previous is not null && !CanReplaceNotification(previous, scope, notice)) return;
            var priority = Enum.Parse<SchoolNotificationPriority>(notice.Priority, true);
            var window = new SchoolNotificationWindow(new(string.IsNullOrWhiteSpace(notice.Title) ? "学校通知" : notice.Title,
                string.IsNullOrWhiteSpace(notice.Content) ? "（此通知没有正文）" : notice.Content,
                string.IsNullOrWhiteSpace(notice.Source) ? "学校通知" : notice.Source, notice.PublishAt, priority));
            // Shutdown releases A's attention and lease without a user dismissal. Keep B's lease throughout.
            previous?.Shutdown();
            _schoolNotification = window; _shownNotice = notice; _shownScope = scope;
            _lastNotificationRead = Stopwatch.GetTimestamp();
            bool Current() => !_lifetime.IsCancellationRequested && ReferenceEquals(_schoolNotification, window) && !window.Invalidated;
            bool rendered = false;
            Task<bool>? displayReceipt = null;
            async Task<bool> Mark(string action)
            {
                if (!Current()) return false;
                try
                {
                    var generation = window.VerificationGeneration;
                    var response = await NotificationRequestAsync(new(action, scope, notice.PublicationId, notice.Revision));
                    if (!Current() || generation != window.VerificationGeneration) return false;
                    if (response.ErrorCode == "NoticeChanged")
                    {
                        window.PauseVerification();
                        return false;
                    }
                    return response.Outcome == "Succeeded" && response.Inbox?.Scope == scope;
                }
                catch (Exception error) when (IsManagementError(error)) { return false; }
            }
            Task<bool> MarkDisplayed()
            {
                // A close can arrive while ContentRendered is still waiting for its receipt.
                if (displayReceipt is { IsCompletedSuccessfully: true, Result: false }) displayReceipt = null;
                return displayReceipt ??= Mark("displayed");
            }
            window.BeforeDismissAsync = async () =>
            {
                if (!rendered || !NotificationDesktopAvailable()) return false;
                if (!await MarkDisplayed() || !Current()) return window.Invalidated;
                return await Mark("dismissed") || window.Invalidated;
            };
            window.ContentRendered += async (_, _) =>
            {
                rendered = true;
                if (Current() && NotificationDesktopAvailable()) await MarkDisplayed();
            };
            var visibleReservation = reservation;
            window.Closed += (_, _) =>
            {
                visibleReservation.Dispose();
                if (!ReferenceEquals(_schoolNotification, window)) return;
                _schoolNotification = null; _shownNotice = null; _shownScope = null;
                if (!_lifetime.IsCancellationRequested) UpdateQuickPresentationVisibility();
                if (!window.Invalidated && window.DismissedByUser && inboxVersion is { } version && window.RequiresResponse)
                    Dispatcher.InvokeAsync(() => RestoreNotificationRowFocus(scope, version, notice),
                        System.Windows.Threading.DispatcherPriority.Input);
            };
            ShowNotificationWindow(window);
            reservation = null; // Ownership transferred to Closed.
        }
        finally
        {
            reservation?.Dispose();
            _notificationOpening = false;
            if (NotificationPreviewMessage.Text == OpeningNotificationMessage) NotificationPreviewMessage.Text = "";
        }
    }

    private async void OpenSchoolNotificationClicked(object sender, RoutedEventArgs e) => await OpenSchoolNotificationAsync(sender);

    private async Task OpenSchoolNotificationAsync(object sender)
    {
        if (_lifetime.IsCancellationRequested || sender is not Button { Tag: NpepNoticeSummary summary } || _inboxScope is not { } scope) return;
        if (!summary.PopupEnabled || summary.Dismissed)
        {
            await OpenNotificationReaderAsync(scope, summary);
            return;
        }
        if (_schoolNotification is not null) { _schoolNotification.Activate(); return; }
        if (_notificationPreview is not null) { _notificationPreview.Activate(); return; }
        if (_notificationOpening) return;
        var navigationVersion = _inboxNavigationVersion;
        try
        {
            await ShowSchoolNotificationAsync(scope, summary.PublicationId, summary.Revision, navigationVersion);
        }
        catch (Exception error) when (IsManagementError(error))
        {
            if (!_lifetime.IsCancellationRequested && navigationVersion == _inboxNavigationVersion && scope == _inboxScope)
                NotificationInboxMessage.Text = "无法打开通知，请稍后重试。";
        }
    }
}
