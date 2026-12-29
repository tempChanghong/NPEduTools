using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed class NotificationHistoryTests
{
    private static readonly string Scope = new('a', 64);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-02T01:00:00Z");

    [Fact]
    public void FullLegacyHistoryStillAcceptsNewNoticeWithOriginalReceiptsAndWithdrawalFence()
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        var withdrawn = Notice("formerly-visible", expiresAt: null);
        var current = Notice("current", expiresAt: null);
        var incoming = Notice("new", expiresAt: null);
        var retained = new NoticeReceipt("original-event", withdrawn.PublicationId, 1, "DISMISSED", Now);
        var history = Enumerable.Range(0, 9_998).ToDictionary(i => $"legacy-{i}:1", _ => new NoticeProgress());
        history.Add("formerly-visible:1", new(Displayed: true, Dismissed: true));
        history.Add("current:1", new());
        // Seed the on-disk shape from before lifecycle metadata was introduced.
        Write(directory.Path, new { Scope, Items = new[] { withdrawn, current }, Progress = history, Outbox = new[] { retained } });

        var inbox = new NpepInbox(directory.Path);
        inbox.Apply(Scope, new(Now.AddMinutes(1), 10, [current, incoming]));
        Assert.Equal(incoming, Get(inbox, incoming).Current);
        Assert.Null(Get(inbox, withdrawn).Current);
        var pending = Pending(inbox);
        Assert.Equal(retained, pending[0]);
        Assert.Equal("RECEIVED", pending[1].Stage);

        inbox = new NpepInbox(directory.Path);
        Assert.Equal(pending, Pending(inbox));
        Assert.False(inbox.Snapshot(true, new("poll")).CanPresent);
        var replay = Assert.Throws<NpepException>(() => inbox.Apply(Scope, new(Now, 10, [withdrawn, current])));
        Assert.Equal("SNAPSHOT_INVALIDATED", replay.Code);
        Assert.Null(Get(inbox, withdrawn).Current);
        Assert.Equal(pending, Pending(inbox));

        inbox.Apply(Scope, new(Now.AddMinutes(2), 10, [current, incoming]));
        Assert.Null(Get(inbox, withdrawn).Current);
        Assert.Equal(pending, Pending(inbox));
        Assert.Equal(10_001, Read(directory.Path).Progress.Count);
        Assert.True(Read(directory.Path).Progress["formerly-visible:1"].Dismissed);

        // A current full snapshot can re-authorize a target of the very same revision.
        inbox.Apply(Scope, new(Now.AddMinutes(3), 10, [withdrawn, current, incoming]));
        Assert.Equal(withdrawn, Get(inbox, withdrawn).Current);
        Assert.True(inbox.Snapshot(true, new("poll")).Items.Single(n => n.PublicationId == withdrawn.PublicationId).Dismissed);
        Assert.Equal(pending, Pending(inbox));

        string newScope = new('b', 64);
        inbox.Prepare(newScope);
        inbox.Apply(newScope, new(Now, 10, [withdrawn]));
        Assert.Equal(withdrawn, inbox.Snapshot(true, new("poll")).Current);
        Assert.NotEqual(retained.EventId, Assert.Single(Pending(inbox)).EventId);
    }

    [Fact]
    public void OnlyProvablyExpiredAbsentHistoryWithoutPendingReceiptsIsPrunedAtomically()
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        var inbox = new NpepInbox(directory.Path);
        inbox.Prepare(Scope);
        var confirmed = Notice("expired-confirmed", Now.AddSeconds(30));
        var pending = Notice("expired-pending", Now.AddSeconds(30));
        var withdrawn = Notice("withdrawn", expiresAt: null);
        inbox.Apply(Scope, new(Now, 10, [confirmed, pending, withdrawn]));
        var receipts = Pending(inbox);
        var accepted = receipts.Single(x => x.PublicationId == confirmed.PublicationId);
        inbox.Complete(new() { ["events"] = JsonSerializer.SerializeToNode(new[] { accepted }, Protocol.Json) },
            new() { ["results"] = new JsonArray(new JsonObject { ["eventId"] = accepted.EventId, ["status"] = "ACCEPTED" }) });

        var newNotice = Notice("new", expiresAt: null);
        var next = new NpepNotificationSnapshot(Now.AddMinutes(1), 10, [newNotice]);
        var original = File.ReadAllBytes(InboxPath(directory.Path));
        using (var sharingViolation = File.Open(InboxPath(directory.Path), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(Record.Exception(() => inbox.Apply(Scope, next)) is IOException or UnauthorizedAccessException);
            Assert.Equal(3, Read(directory.Path).Progress.Count);
            Assert.Equal(2, Pending(inbox).Length);
            Assert.Null(Get(inbox, newNotice).Current);
        }
        Assert.Equal(original, File.ReadAllBytes(InboxPath(directory.Path)));

        inbox.Apply(Scope, next);
        inbox = new NpepInbox(directory.Path);
        inbox.Apply(Scope, next);
        var stored = Read(directory.Path);
        Assert.DoesNotContain("expired-confirmed:1", stored.Progress);
        Assert.Contains("expired-pending:1", stored.Progress);
        Assert.Contains("withdrawn:1", stored.Progress);
        Assert.Equal(receipts[1..], Pending(inbox)[..2]);
        Assert.Equal(newNotice, Get(inbox, newNotice).Current);
        Assert.Null(Get(inbox, withdrawn).Current);
        Assert.DoesNotContain(Pending(inbox), e => e.PublicationId == confirmed.PublicationId);
        var expiredReplay = Assert.Throws<NpepException>(() => inbox.Apply(Scope, new(Now.AddMinutes(2), 10, [confirmed])));
        Assert.Equal("SNAPSHOT_INVALIDATED", expiredReplay.Code);
    }

    [Fact]
    public void OlderRevisionAndSameTimestampWithdrawalDoNotReappear()
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        var inbox = new NpepInbox(directory.Path);
        inbox.Prepare(Scope);
        var previous = Notice("notice:with:colons", expiresAt: null);
        var current = previous with { Revision = 2, Content = "更正内容" };
        inbox.Apply(Scope, new(Now.AddSeconds(3), 10, [previous]) { SnapshotTime = Now });
        // Distinct revisions can have the same sampled timestamp and different download lengths.
        inbox.Apply(Scope, new(Now.AddSeconds(1), 10, [current]) { SnapshotTime = Now });
        inbox.Apply(Scope, new(Now.AddMinutes(1), 10, []));
        inbox = new NpepInbox(directory.Path);

        var sameTime = Assert.Throws<NpepException>(() => inbox.Apply(Scope, new(Now.AddMinutes(1), 10, [current])));
        Assert.Equal("SNAPSHOT_INVALIDATED", sameTime.Code);
        var oldRevision = Assert.Throws<NpepException>(() => inbox.Apply(Scope, new(Now.AddMinutes(2), 10, [previous])));
        Assert.Equal("SNAPSHOT_INVALIDATED", oldRevision.Code);
        Assert.Empty(inbox.Snapshot(true, new("poll")).Items);

        inbox.Apply(Scope, new(Now.AddMinutes(2), 10, [current]));
        Assert.Equal(current, Get(inbox, current).Current);
        Assert.Equal(2, Pending(inbox).Length);
    }

    [Fact]
    public async Task RuntimeAcceptsNewSnapshotAfterLegacyHistoryCapAndUploadsOriginalReceipts()
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        var published = Notice("new-notice", expiresAt: null);
        var removed = Notice("removed-notice", expiresAt: null);
        var transmitted = new TaskCompletionSource<NoticeReceipt[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retained = new NoticeReceipt(Guid.NewGuid().ToString("D"), removed.PublicationId, 1, "DISMISSED", Now);
        NpepApi Api(string origin) => new(origin, new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/notifications", StringComparison.Ordinal))
                return Reply(request, new()
                {
                    ["snapshotId"] = Guid.NewGuid().ToString("D"), ["serverTime"] = Now.AddMinutes(1).ToString("O"),
                    ["pollAfterSeconds"] = 10, ["items"] = JsonSerializer.SerializeToNode(new[] { published }, Protocol.Json), ["nextCursor"] = null
                });
            if (request.RequestUri.AbsolutePath.EndsWith("/notification-receipts", StringComparison.Ordinal))
            {
                var receipts = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["events"]!.Deserialize<NoticeReceipt[]>(Protocol.Json)!;
                transmitted.TrySetResult(receipts);
                return Reply(request, new() { ["results"] = new JsonArray(receipts.Select(r => (JsonNode)new JsonObject
                    { ["eventId"] = r.EventId, ["status"] = "ACCEPTED" }).ToArray()) });
            }
            return await server.Send(request);
        }));

        string scope;
        using (var device = new NpepDevice(directory.Path, Api))
        {
            await server.ActivateAsync(device);
            scope = device.NotificationScope();
        }
        var history = Enumerable.Range(0, 9_999).ToDictionary(i => $"history-{i}:1", _ => new NoticeProgress());
        history.Add("removed-notice:1", new(Displayed: true, Dismissed: true));
        Write(directory.Path, new { Scope = scope, Items = new[] { removed }, Progress = history, Outbox = new[] { retained } });

        await using var runtime = new NpepRuntime(() => new(directory.Path, Api), "notice-history", () => new(1, Guid.NewGuid(), "Succeeded", null, ""));
        var sent = await transmitted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(retained, sent[0]);
        Assert.Equal("RECEIVED", sent[1].Stage);
        Assert.Equal(published.PublicationId, sent[1].PublicationId);
        var state = runtime.Handle(new(1, Guid.NewGuid(), "npep.notifications", Notification: new("poll"))).Inbox!;
        Assert.True(state.CanPresent);
        Assert.Equal(published, state.Current);
        Assert.Equal(published.PublicationId, Assert.Single(state.Items).PublicationId);
    }

    [Theory]
    [InlineData(4999, 2)]
    [InlineData(5000, 1)]
    [InlineData(5000, 21)]
    [InlineData(40, 1)]
    public async Task FullStoreDrainsExistingReceiptsBeforePublishingWholeSnapshot(int count, int incoming)
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        var notices = Enumerable.Range(0, incoming).Select(i => Notice($"new-{i}", null) with { Content = new string('x', 2000) }).ToArray();
        var snapshotId = Guid.NewGuid().ToString("D");
        var sent = new System.Collections.Concurrent.ConcurrentQueue<NoticeReceipt[]>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NpepApi Api(string origin) => new(origin, new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/notifications", StringComparison.Ordinal))
                return Reply(request, new()
                {
                    ["snapshotId"] = snapshotId, ["serverTime"] = Now.AddMinutes(1).ToString("O"),
                    ["pollAfterSeconds"] = 10, ["items"] = JsonSerializer.SerializeToNode(
                        request.RequestUri.Query.Contains("cursor=more") ? notices.Skip(20) : notices.Take(20), Protocol.Json),
                    ["nextCursor"] = incoming > 20 && !request.RequestUri.Query.Contains("cursor=more") ? "more" : null
                });
            if (!request.RequestUri.AbsolutePath.EndsWith("/notification-receipts", StringComparison.Ordinal))
                return await server.Send(request);
            var batch = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["events"]!.Deserialize<NoticeReceipt[]>(Protocol.Json)!;
            sent.Enqueue(batch);
            first.TrySetResult();
            await release.Task;
            return Reply(request, new() { ["results"] = new JsonArray(batch.Select(r => (JsonNode)new JsonObject
                { ["eventId"] = r.EventId, ["status"] = "DUPLICATE" }).ToArray()) });
        }));

        var seed = new InboxData();
        using (var device = new NpepDevice(directory.Path, Api))
        {
            await server.ActivateAsync(device);
            seed.Scope = device.NotificationScope();
        }
        for (int n = 0; n < count; n++)
        {
            seed.Progress.Add($"old-{n}:1", new());
            seed.Outbox.Add(new(Guid.NewGuid().ToString("D"), $"old-{n}", 1, "RECEIVED", Now));
        }
        if (count == 40)
        {
            // Each 191-character ASCII key plus JSON delimiters and revision costs 196 bytes.
            int space = 16 * 1024 * 1024 - JsonSerializer.SerializeToUtf8Bytes(seed, Protocol.Json).Length - 1024;
            for (int n = 0; n < space / 196; n++) seed.ExpiredThrough.Add($"archived-{n:D182}", 1);
        }
        Write(directory.Path, seed);
        var probe = new NpepInbox(directory.Path);
        Assert.Throws<NotificationCapacityException>(() => probe.Apply(seed.Scope, new(Now.AddMinutes(1), 10, notices)));

        await using var runtime = new NpepRuntime(() => new(directory.Path, Api), "notice-capacity", () => new(1, Guid.NewGuid(), "Succeeded", null, ""));
        NpepInboxState View() => runtime.Handle(new(1, Guid.NewGuid(), "npep.notifications", Notification: new("poll"))).Inbox!;
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.False(View().CanPresent);
            Assert.Empty(View().Items);
            Assert.Equal(seed.Outbox, Read(directory.Path).Outbox);
        }
        finally { release.TrySetResult(); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!View().CanPresent) await Task.Delay(30, deadline.Token);
        int drained = incoming > 20 ? 40 : 20;
        Assert.Equal(seed.Outbox.Take(drained), sent.SelectMany(x => x));
        var persisted = Read(directory.Path);
        Assert.Equal(notices, persisted.Items);
        Assert.Equal(seed.Outbox.Skip(drained), persisted.Outbox.Take(count - drained));
        Assert.Equal(notices.Select(n => n.PublicationId), persisted.Outbox.Skip(count - drained).Select(r => r.PublicationId));
        Assert.All(persisted.Outbox.Skip(count - drained), r => Assert.Equal("RECEIVED", r.Stage));
        Assert.Equal(persisted.Outbox.Count, persisted.Outbox.Select(r => r.EventId).Distinct().Count());
    }

    [Theory]
    [InlineData("ACTIVE", true, false, "BUSY", "请稍候")]
    [InlineData("ACTIVE", false, true, "PAUSED", "恢复互联")]
    [InlineData("UNPAIRED", false, false, "UNPAIRED", "尚未配对")]
    [InlineData("SUSPENDED", false, false, "SUSPENDED", "联系学校管理员")]
    [InlineData("ACTIVE", false, false, "DISABLED", "暂时无法接收")]
    public void InactiveInboxReturnsOnlyActionableStatus(string state, bool busy, bool paused, string reason, string hint)
    {
        var inbox = NpepRuntime.InactiveNotificationInbox(new(0, state, "STOPPED", "", Busy: busy, ReportingPaused: paused));
        Assert.Equal(reason, inbox.Connection);
        Assert.Contains(hint, inbox.Message);
        Assert.Null(inbox.Scope);
        Assert.Null(inbox.Current);
        Assert.Empty(inbox.Items);
        Assert.False(inbox.CanPresent);
    }

    private static string InboxPath(string path) => Path.Combine(path, "npep.notifications.dpapi");
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Five_hundred_notices_drain_in_bounded_batches_after_complete_pages(bool restartAfterLostAck)
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        var clock = new RuntimeTests.ReceiptTime();
        var notices = Enumerable.Range(0, 500).Select(i => Notice($"item-{i:D3}", null)).ToArray();
        var batches = new List<int>();
        var accepted = new Dictionary<string, string>();
        var snapshot = Guid.NewGuid().ToString("D");
        int pages = 0, duplicates = 0;
        bool restarted = false;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NpepApi Api(string origin) => new(origin, new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/notifications"))
            {
                if (request.RequestUri.Query.Length == 0)
                {
                    pages = 0;
                    batches.Add(0);
                    snapshot = Guid.NewGuid().ToString("D");
                }
                // Withdraw an already received notice after restart.
                var page = notices.Skip(restarted ? 1 : 0).Skip(20 * pages++).Take(20);
                return Reply(request, new()
                {
                    ["snapshotId"] = snapshot, ["serverTime"] = Now.AddSeconds(batches.Count).ToString("O"),
                    ["pollAfterSeconds"] = 10, ["items"] = JsonSerializer.SerializeToNode(page, Protocol.Json),
                    ["nextCursor"] = pages < 25 ? $"more-{pages}" : null
                });
            }
            if (!request.RequestUri.AbsolutePath.EndsWith("/notification-receipts")) return await server.Send(request);
            Assert.Equal(25, pages);
            Assert.InRange(++batches[^1], 1, 3);
            var events = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["events"]!.Deserialize<NoticeReceipt[]>(Protocol.Json)!;
            Assert.Equal(20, events.Length);
            var results = new JsonArray();
            foreach (var item in events)
            {
                Assert.Equal("RECEIVED", item.Stage);
                bool fresh = accepted.TryAdd(item.PublicationId, item.EventId);
                Assert.Equal(accepted[item.PublicationId], item.EventId);
                if (!fresh) duplicates++;
                results.Add(new JsonObject { ["eventId"] = item.EventId, ["status"] = fresh ? "ACCEPTED" : "DUPLICATE" });
            }
            if (restartAfterLostAck && !restarted && batches[^1] == 2)
            {
                lost.SetResult();
                throw new HttpRequestException("ACK lost after commit");
            }
            if (accepted.Count == 500) complete.TrySetResult();
            return Reply(request, new() { ["results"] = results });
        }));
        using (var device = new NpepDevice(directory.Path, Api)) await server.ActivateAsync(device);
        NpepRuntime Open() => new(() => new(directory.Path, Api), "notice-backlog",
            () => new(1, Guid.NewGuid(), "Succeeded", null, ""), receiptTime: clock);
        if (restartAfterLostAck)
        {
            await using (var first = Open()) await lost.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(480, Read(directory.Path).Outbox.Count);
            Assert.Equal(2, Assert.Single(batches));
            server.SessionRequest = null;
            restarted = true;
        }
        await using (var runtime = Open())
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (!complete.Task.IsCompleted)
            {
                // Stop advancing the poll clock once the last batch reaches the server.
                // Otherwise a slow test continuation can trigger an extra empty snapshot.
                await Task.WhenAny(complete.Task, Task.Delay(300, deadline.Token));
                deadline.Token.ThrowIfCancellationRequested();
                if (!complete.Task.IsCompleted) clock.Advance(TimeSpan.FromSeconds(10));
            }
            while (Read(directory.Path).Outbox.Count != 0) await Task.Delay(30, deadline.Token);
        }
        Assert.Equal(500, accepted.Count);
        Assert.Equal(restarted ? 20 : 0, duplicates);
        Assert.Equal(9, batches.Count);
        Assert.Equal(restarted ? 2 : 3, batches[0]);
        Assert.Equal(restarted ? 3 : 1, batches[^1]);
        Assert.Equal(restarted ? 499 : 500, Read(directory.Path).Items.Count);
    }

    private static NpepNotice Notice(string id, DateTimeOffset? expiresAt) =>
        new(id, 1, "测试通知", "测试正文", "NORMAL", Now.AddHours(-1), expiresAt, "学校", true);
    private static NpepInboxState Get(NpepInbox inbox, NpepNotice notice) =>
        inbox.Snapshot(true, new("get", Scope, notice.PublicationId, notice.Revision));
    private static NoticeReceipt[] Pending(NpepInbox inbox) => inbox.Pending()?["events"]?.Deserialize<NoticeReceipt[]>(Protocol.Json) ?? [];

    private static HttpResponseMessage Reply(HttpRequestMessage request, JsonObject data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject
        {
            ["protocolVersion"] = request.Headers.GetValues("X-NPEP-Version").Single(),
            ["requestId"] = request.Headers.GetValues("X-Request-Id").Single(),
            ["serverTime"] = Now.AddMinutes(1).ToString("O"), ["data"] = data
        }.ToJsonString())
    };

    private static void Write(string path, object data)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(data, Protocol.Json);
        try { File.WriteAllBytes(InboxPath(path), NpepVault.Protect(clear, true)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static InboxData Read(string path)
    {
        byte[] clear = NpepVault.Protect(File.ReadAllBytes(InboxPath(path)), false);
        try { return JsonSerializer.Deserialize<InboxData>(clear, Protocol.Json)!; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
