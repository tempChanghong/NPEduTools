using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed partial class RuntimeTests
{
    [Theory]
    [InlineData("request-id")]
    [InlineData("unknown-error")]
    [InlineData("sample-too-old")]
    public async Task Invalid_503_envelope_recovers_automatically_with_same_pairing_and_session(string defect)
    {
        using var directory = new TestDirectory(); var server = new FakeServer(); int broken = 1;
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        await using var runtime = new NpepRuntime(() => new(directory.Path, origin => new NpepApi(origin,
            new Handler(async request => {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/device/status", StringComparison.Ordinal) || Volatile.Read(ref broken) == 0) return await server.Send(request);
                string code = defect switch
                {
                    "unknown-error" => "UPSTREAM_UNKNOWN",
                    "sample-too-old" => "SAMPLE_TOO_OLD",
                    _ => "TEMPORARILY_UNAVAILABLE"
                };
                var response = Fixtures.Reply(request, new(), code, 503);
                if (defect == "request-id") { var envelope = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject(); envelope["requestId"] = NpepProtocol.Id(); response.Content = new StringContent(envelope.ToJsonString()); }
                return response;
            }))), "structured-503-recovery", Sample);
        await Until(() => runtime.Snapshot().Error is not null);
        Assert.Equal("TEMPORARILY_UNAVAILABLE", runtime.Snapshot().Error); Assert.Equal("ACTIVE", runtime.Snapshot().State);
        Assert.Equal("OFFLINE", runtime.Snapshot().Connection);
        Assert.DoesNotContain("未上报", runtime.Snapshot().Message);
        Interlocked.Exchange(ref broken, 0);
        await UntilTlsRecovery(runtime, () => runtime.Snapshot().Connection == "ONLINE");
        Assert.Single(server.Requests, r => r.Path == "device/sessions"); Assert.Single(server.Requests, r => r.Path == "pairings");
        var history = runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!;
        Assert.Contains(history.Events, e => e.Kind == "Failure" && e.Code == "TEMPORARILY_UNAVAILABLE" && e.HttpStatus == 503 && e.Retrying == true);
        Assert.Contains(history.Events, e => e.Kind == "TransportFailure" && e.Endpoint == "Status" && e.RequestId is not null && e.HttpStatus == 503);
        Assert.Contains(history.Events, e => e.Kind == "Recovered");
        Assert.Null(runtime.Snapshot().Error);
        Assert.Null(runtime.Handle(new(1, Guid.NewGuid(), "npep.status")).ConnectionHistory);
    }
    [Theory]
    [InlineData("AUTH_INVALID", 401)]
    [InlineData("CREDENTIAL_EXPIRED", 401)]
    [InlineData("BINDING_CHANGED", 409)]
    [InlineData("SESSION_SUPERSEDED", 409)]
    [InlineData("SESSION_SUPERSEDED", 408)]
    [InlineData("INSTANCE_MISMATCH", 503)]
    public async Task Verified_terminal_refusal_does_not_auto_resume_even_with_a_transient_status(string code, int status)
    {
        using var directory = new TestDirectory(); var server = new FakeServer();
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        await using var runtime = new NpepRuntime(() => new(directory.Path, origin => new NpepApi(origin, new Handler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/device/status", StringComparison.Ordinal) ? Task.FromResult(Fixtures.Reply(request, new(), code, status)) : server.Send(request)))), "fenced-refusal", Sample);
        await Until(() => runtime.Snapshot().State == "SUSPENDED");
        Assert.Equal("STOPPED", runtime.Snapshot().Connection);
        Assert.Equal(Fixtures.Data("registrationResponse").Text("credentialExpiresAt"), runtime.Snapshot().CredentialExpiresAt);
        Assert.Null(runtime.Snapshot().RefusedRequestId);
        if (code == "CREDENTIAL_EXPIRED") Assert.Contains("已确认设备授权到期", runtime.Snapshot().Message);
        if (code == "AUTH_INVALID") Assert.Contains("连接被拒绝", runtime.Snapshot().Message);
        Assert.Contains(runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!.Events, e => e.Kind == "Failure" && e.Code == code && e.Retrying == false);
        await Task.Delay(700); Assert.Single(server.Requests, r => r.Path == "device/sessions");
    }

    [Fact]
    public async Task Live_status_is_sampled_and_sent_while_study_configuration_is_still_waiting()
    {
        using var directory = new TestDirectory(); var server = new FakeServer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var device = new NpepDevice(directory.Path, origin => new NpepApi(origin, new Handler(async request => {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/device/study-settings", StringComparison.Ordinal)) return await server.Send(request);
            entered.TrySetResult(); await release.Task;
            var response = Fixtures.Reply(request, new(), "TEMPORARILY_UNAVAILABLE", 503);
            var envelope = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject(); envelope["protocolVersion"] = "0.10";
            response.Content = new StringContent(envelope.ToJsonString()); return response;
        })));
        await server.ActivateAsync(device); await device.OpenSessionAsync();
        Task<System.Text.Json.Nodes.JsonObject>? report = null;
        var context = await device.ControlContextAsync(Guid.Empty, default);
        context.Remove("controlEpoch");
        int samples = 0; var pending = device.StudyAsync(context, null, CancellationToken.None);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            report = device.ReportAsync(() => { Interlocked.Increment(ref samples); return new(NpepStatusReader.Map(Sample(), "fixture"), System.Diagnostics.Stopwatch.GetTimestamp()); });
            await report.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, samples); Assert.False(pending.IsCompleted);
            release.TrySetResult();
            Assert.Equal("TEMPORARILY_UNAVAILABLE", (await Assert.ThrowsAsync<NpepException>(() => pending)).Code);
            Assert.Equal(1, samples); Assert.Equal("ACTIVE", device.View().Text("state"));
            Assert.Single(server.Requests, r => r.Path == "device/status"); Assert.Single(server.Requests, r => r.Path == "device/sessions");
        } finally { release.TrySetResult(); try { await pending; } catch (NpepException) { } if (report is not null) await report; }
    }
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Authorization_refusal_with_interrupted_body_still_suspends_pairing(int status)
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        Guid id;
        await using (var runtime = new NpepRuntime(() => new(directory.Path, origin => new NpepApi(origin,
            new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/device/status", StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)
                    { Content = new StreamContent(new BrokenHttpBodyStream()) }) : server.Send(request)))), "auth-body-rejection", Sample))
        {
            await Until(() => runtime.Snapshot().State == "SUSPENDED");
            Assert.Equal("STOPPED", runtime.Snapshot().Connection);
            Assert.Equal("AUTH_INVALID", runtime.Snapshot().Error);
            Assert.Contains("连接被拒绝", runtime.Snapshot().Message);
            id = Assert.IsType<Guid>(runtime.Snapshot().RefusedRequestId);
            var history = runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!;
            Assert.Contains(history.Events, e => e.RequestId == id && e.HttpStatus == status);
        }
        await using var restored = new NpepRuntime(() => new(directory.Path, server.Api), "auth-restart", Sample);
        using var frame = new MemoryStream();
        await Protocol.WriteAsync(frame, restored.Handle(new(1, Guid.NewGuid(), "npep.status")), CancellationToken.None);
        frame.Position = 0;
        var snapshot = (await Protocol.ReadAsync<HostResponse>(frame, CancellationToken.None)).Npep!;
        Assert.Equal("SUSPENDED", snapshot.State);
        Assert.Equal("AUTH_INVALID", snapshot.Error);
        Assert.Equal(id, snapshot.RefusedRequestId);
        Assert.Equal(Fixtures.Data("registrationResponse").Text("credentialExpiresAt"), snapshot.CredentialExpiresAt);
    }
    [Fact]
    public async Task Actual_runtime_reports_while_study_configuration_waits_and_never_needs_manual_resume()
    {
        using var directory = new TestDirectory(); var server = new FakeServer();
        using (var prepared = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(prepared);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NpepDevice? shared = null; Task<System.Text.Json.Nodes.JsonObject>? slow = null; int samples = 0;
        async Task<System.Text.Json.Nodes.JsonObject> ReadConfiguration(NpepDevice device)
        {
            var context = await device.ControlContextAsync(Guid.Empty, default);
            context.Remove("controlEpoch");
            return await device.StudyAsync(context, null, default);
        }
        var runtime = new NpepRuntime(() => shared = new(directory.Path, origin => new NpepApi(origin, new Handler(async request => {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/device/study-settings", StringComparison.Ordinal)) {
                entered.TrySetResult(); await release.Task;
                var response = Fixtures.Reply(request, new(), "TEMPORARILY_UNAVAILABLE", 503);
                var envelope = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject(); envelope["protocolVersion"] = "0.10";
                response.Content = new StringContent(envelope.ToJsonString()); return response;
            }
            var reply = await server.Send(request);
            if (path.EndsWith("/device/sessions", StringComparison.Ordinal)) slow = ReadConfiguration(shared!);
            return reply;
        }))), "actual-queued-runtime", () => { Interlocked.Increment(ref samples); return Sample(); });
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => runtime.Snapshot().Connection == "ONLINE", TimeSpan.FromSeconds(2));
            Assert.False(slow!.IsCompleted);
            release.TrySetResult();
            Assert.Equal("TEMPORARILY_UNAVAILABLE", (await Assert.ThrowsAsync<NpepException>(() => slow)).Code);
            Assert.Equal(1, samples); Assert.Null(runtime.Snapshot().Error); Assert.Equal("ACTIVE", runtime.Snapshot().State);
            Assert.Single(server.Requests, r => r.Path == "device/status"); Assert.Single(server.Requests, r => r.Path == "device/sessions"); Assert.Single(server.Requests, r => r.Path == "pairings");
            var history = runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!;
            Assert.DoesNotContain(history.Events, e => e.Kind == "QueueWait" && e.Endpoint == "Status");
            Assert.DoesNotContain(history.Events, e => e.Kind == "Failure");
        } finally { release.TrySetResult(); if (slow is not null) try { await slow; } catch (NpepException) { } await runtime.DisposeAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http_response_failure_does_not_suspend_pairing_and_status_recovers_automatically(bool bodyInterrupted)
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        int broken = 1;
        await using var runtime = new NpepRuntime(() => new(directory.Path, origin => new NpepApi(origin,
            new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/device/status", StringComparison.Ordinal)
                && Volatile.Read(ref broken) == 1
                    ? Task.FromResult(new HttpResponseMessage(bodyInterrupted ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.BadGateway)
                        { Content = bodyInterrupted ? new StreamContent(new BrokenHttpBodyStream()) : new StringContent("<html>temporary gateway failure</html>") })
                    : server.Send(request)))), "gateway-recovery", Sample);
        await Until(() => runtime.Snapshot().Error is not null);
        Assert.Equal(bodyInterrupted ? "NETWORK_UNAVAILABLE" : "TEMPORARILY_UNAVAILABLE", runtime.Snapshot().Error);
        Assert.Equal("ACTIVE", runtime.Snapshot().State);
        Assert.Equal("OFFLINE", runtime.Snapshot().Connection);
        Interlocked.Exchange(ref broken, 0);
        await UntilTlsRecovery(runtime, () => runtime.Snapshot().Connection == "ONLINE");
        Assert.Null(runtime.Snapshot().Error);
        Assert.Single(server.Requests, request => request.Path == "device/sessions");
        Assert.Single(server.Requests, request => request.Path == "pairings");
    }

    [Fact]
    public async Task Slow_status_sample_is_discarded_and_reporter_recovers_without_repairing()
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        int samples = 0;
        HostResponse ReadSample()
        {
            // Reproduce the real monotonic sample-age rejection, without sensors or
            // changing the five-second wire freshness limit.
            if (Interlocked.Increment(ref samples) == 1) Thread.Sleep(5300);
            return Sample();
        }
        await using var runtime = new NpepRuntime(() => new(directory.Path, server.Api), "sample-recovery", ReadSample);
        await Command(runtime, "inspect"); await Command(runtime, "pair", server);
        await Command(runtime, "poll"); await Command(runtime, "confirm", server);
        await Until(() => runtime.Snapshot().Error == "SAMPLE_TOO_OLD", TimeSpan.FromSeconds(12));
        var missedSample = runtime.Snapshot();
        Assert.Equal("ACTIVE", missedSample.State);
        Assert.Equal("OFFLINE", missedSample.Connection);
        Assert.Null(missedSample.LastReceivedAt);
        Assert.Contains("本机状态样本已过期", missedSample.Message);
        Assert.Contains("未上报", missedSample.Message);
        Assert.DoesNotContain(server.Requests, request => request.Path == "device/status");
        await Until(() => runtime.Snapshot().Connection == "ONLINE", TimeSpan.FromSeconds(4));
        Assert.True(Volatile.Read(ref samples) >= 2);
        Assert.Null(runtime.Snapshot().Error);
        Assert.Single(server.Requests, request => request.Path == "device/sessions");
        Assert.Single(server.Requests, request => request.Path == "device/status");
    }

    [Fact]
    public async Task Unsent_status_sample_preserves_only_the_original_online_receipt_and_allows_the_study_cycle()
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        var time = new ReceiptTime();
        int samples = 0, statusRequests = 0, sessions = 0;
        HostResponse ReadSample()
        {
            if (Interlocked.Increment(ref samples) == 2) Thread.Sleep(5300);
            return Sample();
        }
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/device/status", StringComparison.Ordinal)) Interlocked.Increment(ref statusRequests);
            if (path.EndsWith("/device/sessions", StringComparison.Ordinal)) Interlocked.Increment(ref sessions);
            if (!path.Contains("/device/study-settings", StringComparison.Ordinal)) return await server.Send(request);
            var data = StudyProtocolTests.Configuration;
            if (path.EndsWith("/receipt", StringComparison.Ordinal))
                data = new() { ["confirmed"] = true, ["version"] = data["version"]!.DeepClone() };
            else
            {
                var registration = server.Registration();
                var identity = new JsonObject();
                foreach (string field in new[] { "serverInstanceId", "deploymentEpoch", "deviceId", "bindingRevision", "credentialGeneration" })
                    identity[field] = registration[field]!.DeepClone();
                data["identity"] = identity;
            }
            var response = Fixtures.Reply(request, data);
            var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            envelope["protocolVersion"] = "0.10";
            response.Content = new StringContent(envelope.ToJsonString());
            return response;
        }

        await using var runtime = new NpepRuntime(() => new(directory.Path, origin => new(origin, new Handler(Send))),
            "existing-receipt", ReadSample, receiptTime: time);
        NpepConnectionHistory History() => runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!;
        await Until(() => runtime.Snapshot().Connection == "ONLINE");
        string? originalReceipt = runtime.Snapshot().LastReceivedAt;
        Assert.NotNull(originalReceipt);
        time.Advance(TimeSpan.FromSeconds(25));

        await Until(() => runtime.Snapshot().Error == "SAMPLE_TOO_OLD", TimeSpan.FromSeconds(32));
        var awaitingSample = runtime.Snapshot();
        Assert.Equal("ONLINE", awaitingSample.Connection);
        Assert.Equal(originalReceipt, awaitingSample.LastReceivedAt);
        Assert.Contains("未上报", awaitingSample.Message);
        Assert.Equal(1, Volatile.Read(ref statusRequests));
        Assert.Contains(History().Events, item => item is { Kind: "Failure", Code: "SAMPLE_TOO_OLD", HttpStatus: null });
        Assert.DoesNotContain(History().Events, item => item.Kind == "Recovered");

        var study = new StudyFixture();
        await runtime.StudyCycleAsync(study, CancellationToken.None);
        Assert.Equal(1, study.Applied);
        time.Advance(TimeSpan.FromSeconds(34));
        Assert.Equal("ONLINE", runtime.Snapshot().Connection);
        time.Advance(TimeSpan.FromSeconds(1));
        var expired = runtime.Snapshot();
        Assert.Equal("OFFLINE", expired.Connection);
        Assert.Equal(originalReceipt, expired.LastReceivedAt);
        Assert.Null(expired.Error);

        await Until(() => runtime.Snapshot() is { Connection: "ONLINE", Error: null }, TimeSpan.FromSeconds(4));
        Assert.Contains(History().Events, item => item.Kind == "Recovered");
        Assert.Equal(2, Volatile.Read(ref statusRequests));
        Assert.Equal(1, Volatile.Read(ref sessions));
    }

    [Fact]
    public async Task Unsent_sample_does_not_replace_a_real_network_failure_before_a_fresh_receipt()
    {
        using var directory = new TestDirectory();
        var server = new FakeServer();
        using (var device = new NpepDevice(directory.Path, server.Api)) await server.ActivateAsync(device);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int samples = 0, sends = 0;
        HostResponse ReadSample()
        {
            if (Interlocked.Increment(ref samples) == 3) Thread.Sleep(5300);
            return Sample();
        }
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/device/status", StringComparison.Ordinal))
            {
                int attempt = Interlocked.Increment(ref sends);
                if (attempt == 2) throw new HttpRequestException("isolated network failure");
                if (attempt == 3)
                {
                    retryStarted.TrySetResult();
                    await releaseRetry.Task;
                }
            }
            return await server.Send(request);
        }
        await using var runtime = new NpepRuntime(() => new(directory.Path, origin => new(origin, new Handler(Send))),
            "network-before-sample", ReadSample);
        NpepConnectionHistory History() => runtime.Handle(new(1, Guid.NewGuid(), "npep.diagnostics")).ConnectionHistory!;
        try
        {
            await Until(() => runtime.Snapshot().Connection == "ONLINE");
            string? receipt = runtime.Snapshot().LastReceivedAt;
            Assert.NotNull(receipt);
            await Until(() => runtime.Snapshot().Error == "NETWORK_UNAVAILABLE", TimeSpan.FromSeconds(25));
            var networkFailure = runtime.Snapshot();
            Assert.Equal("OFFLINE", networkFailure.Connection);
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(28));
            Assert.Equal(4, Volatile.Read(ref samples));
            Assert.Contains(History().Events, item => item is { Kind: "Failure", Code: "SAMPLE_TOO_OLD", HttpStatus: null });
            Assert.DoesNotContain(History().Events, item => item.Kind == "Recovered");
            var waiting = runtime.Snapshot();
            Assert.Equal("OFFLINE", waiting.Connection);
            Assert.Equal("NETWORK_UNAVAILABLE", waiting.Error);
            Assert.Equal(networkFailure.Message, waiting.Message);
            Assert.Equal(receipt, waiting.LastReceivedAt);
        }
        finally { releaseRetry.TrySetResult(); }

        await Until(() => runtime.Snapshot() is { Connection: "ONLINE", Error: null });
        Assert.Contains(History().Events, item => item.Kind == "Recovered");
        Assert.Equal(3, Volatile.Read(ref sends));
    }

    internal sealed class ReceiptTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
