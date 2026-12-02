using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed class NotificationStoreRecoveryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-25T01:00:00Z");
    private static NpepNotice Notice(string id) => new(id, 1, "隔离学校通知", "合成正文", "NORMAL",
        Now.AddMinutes(-1), Now.AddHours(1), "隔离学校", true);
    private static HostRequest Poll() => new(1, Guid.NewGuid(), "npep.notifications", Notification: new("poll"));
    private static HostResponse Sample() => new(1, Guid.NewGuid(), "Succeeded", null, "fixture status");
    private static string InboxPath(TestDirectory directory) => Path.Combine(directory.Path, "npep.notifications.dpapi");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Locked_inbox_recovers_without_restarting_and_respects_current_binding(bool changedBinding)
    {
        using var folder = new TestDirectory();
        var school = new FakeServer();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<JsonArray>(TaskCreationOptions.RunContinuationsAsynchronously);
        NpepNotice former = Notice("earlier"), fresh = Notice("fresh");
        NpepApi Api(string origin) => new(origin, new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/notifications"))
            {
                started.TrySetResult();
                await releaseSnapshot.Task;
                return Reply(request, new()
                {
                    ["snapshotId"] = Guid.NewGuid().ToString("D"), ["serverTime"] = Now.ToString("O"),
                    ["pollAfterSeconds"] = 10, ["nextCursor"] = null,
                    ["items"] = JsonSerializer.SerializeToNode(new[] { former, fresh }, Protocol.Json)
                });
            }
            if (!request.RequestUri.AbsolutePath.EndsWith("/notification-receipts")) return await school.Send(request);
            var body = NpepProtocol.Parse(await request.Content!.ReadAsByteArrayAsync());
            var events = body["events"]!.AsArray();
            sent.TrySetResult((JsonArray)events.DeepClone());
            return Reply(request, new()
            {
                ["results"] = new JsonArray(events.Select(evt => (JsonNode)new JsonObject
                    { ["eventId"] = evt!["eventId"]!.DeepClone(), ["status"] = "ACCEPTED", ["code"] = null }).ToArray())
            });
        }));

        string scope;
        using (var device = new NpepDevice(folder.Path, Api))
        {
            await school.ActivateAsync(device);
            scope = device.NotificationScope();
        }
        var seed = new NpepInbox(folder.Path);
        string originalScope = changedBinding ? new('a', 64) : scope;
        seed.Prepare(originalScope);
        seed.Apply(originalScope, new(Now, 10, [former]));
        Assert.True(seed.Mark(new("displayed", originalScope, former.PublicationId, former.Revision)));
        Assert.True(seed.Mark(new("dismissed", originalScope, former.PublicationId, former.Revision)));
        var original = seed.Pending()!["events"]!.AsArray();

        using var held = File.Open(InboxPath(folder), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await using var runtime = new NpepRuntime(() => new(folder.Path, Api), "fixture", Sample);
        NpepInboxState View() => runtime.Handle(Poll()).Inbox!;
        try
        {
            Assert.Equal("UNAVAILABLE", View().Connection);
            Assert.Empty(View().Items);
            Assert.Equal("NotificationStoreUnavailable", runtime.Handle(new(1, Guid.NewGuid(), "npep.notifications",
                Notification: new("displayed", scope, former.PublicationId, former.Revision))).ErrorCode);
            await Until(() => runtime.Snapshot().Connection == "ONLINE");
            Assert.False(started.Task.IsCompleted);
            Assert.False(View().CanPresent);

            if (changedBinding) await SetPaused(true);
            held.Dispose();
            if (changedBinding)
            {
                await Until(() => View().Connection == "DISABLED");
                Assert.False(started.Task.IsCompleted);
                Assert.Empty(View().Items);
                await SetPaused(false);
            }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(View().Items);
            Assert.False(View().CanPresent);
            releaseSnapshot.TrySetResult();
            await Until(() => View() is { CanPresent: true, Items.Count: 2 });
            var view = View();
            Assert.Equal(scope, view.Scope);
            Assert.Equal(changedBinding, !view.Items.Single(r => r.PublicationId == former.PublicationId).Dismissed);
            Assert.Equal(changedBinding ? former.PublicationId : fresh.PublicationId, view.Current!.PublicationId);

            JsonArray receipts = await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (changedBinding)
            {
                Assert.Equal(2, receipts.Count);
                Assert.All(receipts, evt => Assert.Equal("RECEIVED", evt!["stage"]!.GetValue<string>()));
                Assert.Empty(receipts.Select(evt => evt!["eventId"]!.GetValue<string>())
                    .Intersect(original.Select(evt => evt!["eventId"]!.GetValue<string>())));
            }
            else
            {
                Assert.Equal(4, receipts.Count);
                Assert.True(JsonNode.DeepEquals(original, new JsonArray(receipts.Take(3).Select(evt => evt!.DeepClone()).ToArray())));
                Assert.Equal(fresh.PublicationId, receipts[3]!["publicationId"]!.GetValue<string>());
            }
            await Until(() =>
            {
                try { return new NpepInbox(folder.Path).Pending() is null; }
                catch (IOException) { return false; }
            });
        }
        finally { releaseSnapshot.TrySetResult(); }

        async Task SetPaused(bool paused)
        {
            Assert.Equal("Accepted", runtime.Handle(new(1, Guid.NewGuid(), "npep.command",
                Npep: new(paused ? "pause" : "resume", runtime.Snapshot().Revision))).Outcome);
            await Until(() => !runtime.Snapshot().Busy);
            Assert.Equal(paused, runtime.Snapshot().ReportingPaused);
        }
    }

    [Fact]
    public async Task Releasing_a_locked_damaged_inbox_never_replaces_its_bytes()
    {
        using var folder = new TestDirectory();
        var school = new FakeServer();
        int notificationRequests = 0;
        NpepApi Api(string origin) => new(origin, new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/notification", StringComparison.Ordinal)) Interlocked.Increment(ref notificationRequests);
            return school.Send(request);
        }));
        using (var device = new NpepDevice(folder.Path, Api)) await school.ActivateAsync(device);
        byte[] damaged = [1, 3, 2, 9];
        File.WriteAllBytes(InboxPath(folder), damaged);
        using var held = File.Open(InboxPath(folder), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await using var runtime = new NpepRuntime(() => new(folder.Path, Api), "fixture", Sample);
        NpepInboxState View() => runtime.Handle(Poll()).Inbox!;
        Assert.Equal("UNAVAILABLE", View().Connection);
        Assert.Contains("占用", View().Message);
        held.Dispose();
        await Until(() => View().Message.Contains("无法读取"));
        Assert.Equal("UNAVAILABLE", View().Connection);
        Assert.False(View().CanPresent);
        Assert.Empty(View().Items);
        await Until(() => runtime.Snapshot().Connection == "ONLINE");
        Assert.Equal(0, Volatile.Read(ref notificationRequests));
        Assert.Equal(damaged, File.ReadAllBytes(InboxPath(folder)));
    }

    [Fact]
    public async Task A_known_inbox_moved_while_locked_is_not_rebuilt_as_empty()
    {
        using var folder = new TestDirectory();
        var school = new FakeServer();
        string scope;
        using (var device = new NpepDevice(folder.Path, school.Api))
        {
            await school.ActivateAsync(device);
            scope = device.NotificationScope();
        }
        var seed = new NpepInbox(folder.Path);
        seed.Prepare(scope);
        seed.Apply(scope, new(Now, 10, [Notice("earlier")]));
        byte[] original = File.ReadAllBytes(InboxPath(folder));
        string moved = Path.Combine(folder.Path, "isolated-original.dpapi");
        using var held = File.Open(InboxPath(folder), FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
        await using var runtime = new NpepRuntime(() => new(folder.Path, school.Api), "fixture", Sample);
        NpepInboxState View() => runtime.Handle(Poll()).Inbox!;
        Assert.Contains("占用", View().Message);
        File.Move(InboxPath(folder), moved);
        held.Dispose();
        await Until(() => View().Message.Contains("找不到"));
        await Until(() => runtime.Snapshot().Connection == "ONLINE");
        Assert.Equal("UNAVAILABLE", View().Connection);
        Assert.False(File.Exists(InboxPath(folder)));
        Assert.Equal(original, File.ReadAllBytes(moved));
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, JsonObject data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject
        {
            ["protocolVersion"] = request.Headers.GetValues("X-NPEP-Version").Single(),
            ["requestId"] = request.Headers.GetValues("X-Request-Id").Single(), ["serverTime"] = Now.ToString("O"), ["data"] = data
        }.ToJsonString())
    };

    private static async Task Until(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(30, deadline.Token);
    }
}
