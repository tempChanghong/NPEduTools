using System.Net;
using System.Text.Json.Nodes;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed partial class RuntimeTests
{
    [Theory]
    [InlineData(429, 16, 23)]
    [InlineData(503, 23, 16)]
    public async Task Plan_and_control_obey_one_limit_across_pause_and_resume(int status, int header, int body)
    {
        using var dir = new TestDirectory();
        var server = new FakeServer();
        var clock = new ReceiptTime();
        int calls = 0;
        using var device = new NpepDevice(dir.Path, origin => new(origin, new Handler(async request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/exam-plans") &&
                !request.RequestUri.AbsolutePath.EndsWith("/runtime-operations")) return await server.Send(request);
            calls++;
            var reply = Fixtures.Reply(request, new(), status == 429 ? "RATE_LIMITED" : "INTERNAL_ERROR", status);
            var envelope = JsonNode.Parse(await reply.Content.ReadAsStringAsync())!;
            envelope["protocolVersion"] = request.Headers.GetValues("X-NPEP-Version").Single();
            envelope["error"]!["retryAfterSeconds"] = body;
            reply.Content = new StringContent(envelope.ToJsonString());
            reply.Headers.Date = DateTimeOffset.UtcNow.AddDays(-2);
            reply.Headers.RetryAfter = new(reply.Headers.Date.Value.AddSeconds(header));
            return reply;
        }))) { RetryTime = clock };
        await server.ActivateAsync(device);
        await device.OpenSessionAsync();
        var context = await device.ControlContextAsync(Guid.Empty, default);
        var error = await Assert.ThrowsAsync<NpepException>(() =>
            device.PlanAsync(context, "device/exam-plans", "poll", null, null, default));
        Assert.Equal(23, error.RetryAfterSeconds);
        for (int i = 0; i < 2; i++)
        {
            await device.SetReportingPausedAsync(true);
            await device.SetReportingPausedAsync(false);
            context = await device.ControlContextAsync(Guid.Empty, default);
            clock.Advance(TimeSpan.FromSeconds(11));
            var cooling = await Assert.ThrowsAsync<NpepException>(() =>
                device.ControlAsync(context, "device/runtime-operations", "deviceOperations", null, null, default));
            Assert.Equal("RATE_LIMITED", cooling.Code);
            Assert.Equal(1, calls);
        }
        clock.Advance(TimeSpan.FromSeconds(2));
        var next = await Assert.ThrowsAsync<NpepException>(() =>
            device.ControlAsync(context, "device/runtime-operations", "deviceOperations", null, null, default));
        Assert.Equal(23, next.RetryAfterSeconds);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Noise_exchange_and_protection_status_honor_separate_retry_hints()
    {
        using var dir = new TestDirectory();
        var server = new FakeServer();
        var clock = new ReceiptTime();
        var noise = new ManagedNoise();
        int calls = 0;
        using var device = new NpepDevice(dir.Path, origin => new(origin, new Handler(async request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/device/noise")) return await server.Send(request);
            calls++;
            bool exchange = request.RequestUri.AbsolutePath.EndsWith("/noise-exchange");
            var reply = Fixtures.Reply(request, new(), "RATE_LIMITED", 429);
            var envelope = JsonNode.Parse(await reply.Content.ReadAsStringAsync())!;
            envelope["protocolVersion"] = request.Headers.GetValues("X-NPEP-Version").Single();
            envelope["error"]!["retryAfterSeconds"] = exchange ? 8 : 31;
            reply.Content = new StringContent(envelope.ToJsonString());
            reply.Headers.RetryAfter = new(TimeSpan.FromSeconds(17));
            return reply;
        }))) { RetryTime = clock };
        await server.ActivateAsync(device);
        await device.OpenSessionAsync();
        var context = await device.ControlContextAsync(Guid.Empty, default);
        var exchange = await Assert.ThrowsAsync<NpepException>(() => device.NoiseAsync(new()
        {
            ["requestId"] = NpepProtocol.Id(), ["context"] = context.Copy(), ["sequence"] = 1,
            ["status"] = noise.Observe(), ["reports"] = noise.Reports(), ["receipts"] = noise.Receipts()
        }, default));
        Assert.Equal(17, exchange.RetryAfterSeconds);
        var status = await Assert.ThrowsAsync<NpepException>(() => device.NoiseManagementAsync("status", new()
        {
            ["requestId"] = NpepProtocol.Id(), ["context"] = context.Copy(), ["protection"] = noise.ObserveProtection()
        }, default));
        Assert.Equal(31, status.RetryAfterSeconds);
        Assert.Equal(2, calls);
        clock.Advance(TimeSpan.FromSeconds(18));
        Assert.False(device.Cooling(NpepGroup.NoiseExchange));
        Assert.True(device.Cooling(NpepGroup.NoiseManagementStatus));
        Assert.False(device.Cooling(NpepGroup.NoiseManagementAuthorize));
    }

    [Fact]
    public async Task Concurrent_success_cannot_shorten_cooldown_and_cancellation_does_not_extend_it()
    {
        var clock = new ReceiptTime();
        var budget = new NpepRetryBudget(clock);
        var late = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        const NpepGroup group = NpepGroup.RuntimeDevice;
        var started = budget.SendAsync(group, default, () => late.Task);
        await Assert.ThrowsAsync<TaskCanceledException>(() => budget.SendAsync<int>(group, default,
            () => throw new TaskCanceledException("HTTP timeout")));
        late.SetResult(1);
        await started;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(budget.Cooling(group));
        Assert.False(budget.Cooling(NpepGroup.NoiseExchange));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<HttpRequestException>(() => budget.SendAsync<int>(group, default,
            () => throw new HttpRequestException()));
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(budget.Cooling(group));
        clock.Advance(TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => budget.SendAsync<int>(group, cancellation.Token,
            () => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); }));
        Assert.False(budget.Cooling(group));
    }

    [Fact]
    public async Task Notification_budgets_are_independent_and_bound_failed_requests_in_a_rolling_minute()
    {
        var clock = new ReceiptTime();
        var budget = new NpepRetryBudget(clock);
        int sent = 0;
        Task<int> Send(NpepGroup group) => budget.SendAsync(group, default, () => Task.FromResult(++sent));
        foreach (var (group, limit) in new[] { (NpepGroup.Notifications, 12), (NpepGroup.NotificationPages, 180),
            (NpepGroup.NotificationReceipts, 30) })
        {
            for (int i = 0; i < limit - 1; i++) await Send(group);
            await Assert.ThrowsAsync<NpepException>(() => budget.SendAsync<int>(group, default,
                () => throw new NpepException("NOT_FOUND", 404)));
            Assert.Equal(60, (await Assert.ThrowsAsync<NpepException>(() => Send(group))).RetryAfterSeconds);
        }
        Assert.Equal(219, sent);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(220, await Send(NpepGroup.NotificationReceipts));
    }
}
