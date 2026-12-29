using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepRuntime
{
    private enum InboxOpen { Opened, Busy, Unavailable }
    private NpepInbox? _inbox;
    private Task _notificationLoop = Task.CompletedTask;
    private CancellationTokenSource? _notificationNetwork;
    private string? _inboxError;
    private int _notificationWake;
    private void InitializeNotifications()
    {
        if (_device is null) return;
        if (OpenNotificationInbox(requireExisting: false) != InboxOpen.Unavailable)
            _notificationLoop = Task.Run(NotificationLoopAsync);
    }

    private InboxOpen OpenNotificationInbox(bool requireExisting)
    {
        try
        {
            var inbox = new NpepInbox(_device!.DataDirectory, requireExisting);
            lock (_sync)
            {
                if (_disposed) return InboxOpen.Unavailable;
                _inbox = inbox;
                _inboxError = null;
                return InboxOpen.Opened;
            }
        }
        catch (Exception error) when (StorageError(error))
        {
            const int sharingViolation = unchecked((int)0x80070020);
            const int lockViolation = unchecked((int)0x80070021);
            bool busy = error is IOException { HResult: sharingViolation or lockViolation };
            lock (_sync)
                _inboxError = busy ? "本地通知收件箱暂被占用，正在自动重试。" : error is FileNotFoundException or DirectoryNotFoundException
                    ? "找不到原通知收件箱，请核对本机文件。设备状态继续上报。"
                    : "通知收件箱无法读取，原文件已保留。设备状态继续上报。";
            return busy ? InboxOpen.Busy : InboxOpen.Unavailable;
        }
    }
    private HostResponse HandleNotifications(HostRequest request)
    {
        var command = request.Notification;
        if (command is null || !NpepNotificationContract.Valid(command))
            return new(Protocol.Version, request.RequestId, "Rejected", "InvalidNotificationCommand", "通知请求无效。");
        try
        {
            lock (_sync)
            {
                if (_inbox is null)
                {
                    if (command.Action is "displayed" or "dismissed") return new(Protocol.Version, request.RequestId,
                        "Rejected", "NotificationStoreUnavailable", "本次未保存通知回执，请稍后重试。");
                    return new(Protocol.Version, request.RequestId, "Succeeded", null, "通知状态",
                        Inbox: new(null, "UNAVAILABLE", _inboxError ?? "通知服务尚未就绪。", 0, []));
                }
                string? scope = CanExchangeNotifications() ? _device!.ActiveNotificationScope() : null;
                bool awaitingScope = scope is not null && !_inbox.MatchesScope(scope);
                bool allowed = scope is not null && !awaitingScope;
                if (command.Action is "displayed" or "dismissed" && (!allowed || !_inbox.Mark(command)))
                    return new(Protocol.Version, request.RequestId, "Rejected", "NoticeChanged", "通知或连接已变化，请刷新。");
                return new(Protocol.Version, request.RequestId, "Succeeded", null, "通知状态",
                    Inbox: awaitingScope ? new(null, "WAITING", "正在同步当前绑定的学校通知。", 0, []) :
                        allowed ? _inbox.Snapshot(true, command) : InactiveNotificationInbox(_state));
            }
        }
        catch (Exception e) when (Handled(e)) { return new(Protocol.Version, request.RequestId, "Rejected", "NotificationStoreUnavailable", "通知状态未能保存，请重试；不会伪报成功。"); }
    }

    internal static NpepInboxState InactiveNotificationInbox(NpepState state) => state switch
    {
        { State: "SUSPENDED" } => new(null, "SUSPENDED", "学校连接已停用。请联系学校管理员核对服务地址和设备授权。", 0, []),
        { Busy: true } => new(null, "BUSY", "正在更新学校互联状态，请稍候。", 0, []),
        { State: "ACTIVE", ReportingPaused: true } => new(null, "PAUSED", "学校互联已暂停。请在「绑定管理」中选择「恢复互联」。", 0, []),
        { State: "UNPAIRED" } => new(null, "UNPAIRED", "此设备尚未配对。配对后即可接收学校通知。", 0, []),
        _ => new(null, "DISABLED", "暂时无法接收学校通知。", 0, [])
    };

    private async Task NotificationLoopAsync()
    {
        // Only a real sharing/lock failure reaches this loop with no inbox. Reopen the same
        // known file and let the existing scope checks gate every subsequent exchange.
        for (int wait = 250; _inbox is null; wait = Math.Min(wait * 2, 4000))
        {
            try { await Task.Delay(wait, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
            if (OpenNotificationInbox(requireExisting: true) == InboxOpen.Unavailable) return;
        }

        long attemptedAt = 0; double delay = 0; int failures = 0;
        while (!_lifetime.IsCancellationRequested)
        {
            try { await Task.Delay(250, _lifetime.Token); } catch (OperationCanceledException) { break; }
            if (Interlocked.Exchange(ref _notificationWake, 0) == 1) delay = 0;
            if (_receiptTime.GetElapsedTime(attemptedAt).TotalSeconds < delay) continue;
            CancellationTokenSource cancellation;
            lock (_sync)
            {
                if (!CanExchangeNotifications()) continue;
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _notificationNetwork = cancellation;
            }
            using (cancellation)
            try
            {
                string scope;
                lock (_sync)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    scope = _device!.ActiveNotificationScope() ?? throw new NpepException("SESSION_SUPERSEDED");
                    _inbox!.Prepare(scope);
                }
                // No partial page is applied. A fresh complete snapshot is required after a restart.
                var snapshot = await _device.FetchNotificationsAsync(cancellation.Token, scope);
                // Receipt backoff must never delay the next notification read.
                delay = snapshot.PollAfterSeconds;
                await ApplyAndDrainAsync(scope, snapshot, cancellation.Token);
                failures = 0;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (Handled(error) || error is InvalidOperationException or FormatException)
            {
                bool auth;
                string code = IsTlsFailure(error) ? "TLS_VALIDATION_FAILED" : error is NpepException n ? n.Code : error is HttpRequestException or OperationCanceledException ? "NETWORK_UNAVAILABLE" : "NOTIFICATION_STORE_UNAVAILABLE";
                lock (_sync)
                {
                    if (_disposed || cancellation.IsCancellationRequested || _state.Busy) continue;
                    auth = _device!.View().Text("state") == "SUSPENDED";
                    _inbox!.Status(auth ? "DISABLED" : code == "NOTIFICATIONS_UNSUPPORTED" ? "UNSUPPORTED" : "OFFLINE", code switch
                    {
                        "NOTIFICATIONS_UNSUPPORTED" => "学校服务尚未提供通知接口；设备状态继续上报。",
                        "TLS_VALIDATION_FAILED" => "HTTPS 证书验证失败，通知将持续自动重试；每次重试仍严格验证证书。",
                        "SNAPSHOT_INVALIDATED" or "SNAPSHOT_EXPIRED" => "通知列表在同步期间发生变化，将重新获取完整列表。",
                        _ => "通知同步未完成，将重试；错误：" + code
                    });
                }
                // Another channel can suspend the binding before an in-flight notification finishes.
                // A local failure in that notification must not replace its authorization evidence.
                if (auth && error is NpepException { Status: 401 or 403 })
                    Publish("STOPPED", "设备授权已失效，通知与状态上报均已停止。", code, requireSuspended: true);
                delay = code == "NOTIFICATIONS_UNSUPPORTED" ? 300 : Math.Max(Math.Min(60, 5 * (1 << Math.Min(failures++, 4))), (error as NpepException)?.RetryAfterSeconds ?? 0) * (1 + Random.Shared.NextDouble() * .2);
            }
            finally
            {
                lock (_sync) _notificationNetwork = null;
                attemptedAt = _receiptTime.GetTimestamp();
            }
        }
    }

    private async Task ApplyAndDrainAsync(string scope, NpepNotificationSnapshot snapshot, CancellationToken token)
    {
        // NpepInbox uses this same monotonic timestamp for the 60-second display lease.
        long fetchedAt = Stopwatch.GetTimestamp();
        var budget = _device!.RetryBudget(scope);
        bool deferred = false, applied = false;
        const int maxBatches = 3;
        for (int sent = 0; ; sent++)
        {
            JsonObject? pending;
            lock (_sync)
            {
                RequireNotificationScope(scope, token);
                if (Stopwatch.GetElapsedTime(fetchedAt).TotalSeconds >= 60) return;
                if (!applied)
                {
                    try
                    {
                        _inbox!.Apply(scope, snapshot, fetchedAt);
                        // Capacity recovery prioritizes showing the newly admitted snapshot.
                        if (deferred) return;
                        applied = true;
                    }
                    catch (NotificationCapacityException)
                    {
                        if (_inbox!.Pending() is null) throw;
                        deferred = true;
                        _inbox.Status("WAITING", "正在补发回执，稍后同步新通知。");
                    }
                }
                if (sent >= maxBatches || (pending = _inbox!.Pending()) is null) return;
                if (budget.Cooling(NpepGroup.NotificationReceipts))
                {
                    if (applied) _inbox.PendingReceiptMessage();
                    return;
                }
            }
            try
            {
                // Count a batch as successful only after checking all event IDs and persisting the ACK.
                await budget.SendAsync(NpepGroup.NotificationReceipts, token, async () =>
                {
                    var reply = await _device.SendNotificationReceiptsAsync(pending, token, scope);
                    lock (_sync)
                    {
                        RequireNotificationScope(scope, token);
                        _inbox!.Complete(pending, reply);
                    }
                    return reply;
                });
            }
            catch (Exception error) when (!token.IsCancellationRequested && NotificationReceiptUnconfirmed(error))
            {
                lock (_sync)
                {
                    RequireNotificationScope(scope, token);
                    if (deferred) _inbox!.Status("WAITING", "回执暂未上传，稍后重试同步通知。");
                    else _inbox!.PendingReceiptMessage();
                }
                return;
            }
        }
    }

    private bool CanExchangeNotifications() => _state is { State: "ACTIVE", Busy: false, ReportingPaused: false } &&
        _state.Connection != "STOPPED" && !_disposed && !_blocked;

    private static bool NotificationReceiptUnconfirmed(Exception error) => error is HttpRequestException or
        System.Security.Authentication.AuthenticationException or OperationCanceledException or NpepException { Status: 408 or 429 or >= 500 } or
        NpepException { Code: "INVALID_RESPONSE" or "REDIRECT_REJECTED" };

    // Commit while holding _sync so an accepted pause or rebind invalidates a late page or ACK.
    private void RequireNotificationScope(string scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanExchangeNotifications() || _device!.ActiveNotificationScope() != scope)
            throw new NpepException("SESSION_SUPERSEDED");
    }
}
