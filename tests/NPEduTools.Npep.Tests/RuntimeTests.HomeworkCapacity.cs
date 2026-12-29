using System.Diagnostics;
using System.Text.Json.Nodes;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed partial class RuntimeTests
{
    // Opt in to real timer delays with fixtures from KV's export-study-homework-capacity.mjs.
    // Normal CI still exercises the full 128-chunk read and integrity checks without the delay.
    [Fact]
    public async Task Homework_capacity_matrix()
    {
        var root = Environment.GetEnvironmentVariable("NPEP_HOMEWORK_CAPACITY");
        if (string.IsNullOrEmpty(root))
        {
            var (id, bytes) = CapacityPayload(1, 2097152);
            var chunks = Enumerable.Range(0, 128).Select(i => HomeworkChunk((id, bytes), i)).ToArray();
            await ReadCapacitySample(chunks, 0);
            return;
        }
        var samples = new List<Task<string>>();
        foreach (var directory in Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, "16.json"))))
        foreach (int size in new[] { 16, 256, 2048 })
        {
            var chunks = JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory, size + ".json")))!.AsArray()
                .Select(n => n!.AsObject()).ToArray();
            Assert.Equal(size / 16, chunks.Length);
            foreach (int delay in new[] { 50, 150, 250, 500 })
            for (int sample = 0; sample < 3; sample++)
            {
                string prefix = $"{Path.GetFileName(directory)},{size},{delay},{sample},";
                samples.Add(Measure(prefix, chunks, delay));
            }
        }
        Assert.NotEmpty(samples);
        var results = await Task.WhenAll(samples);
        await File.WriteAllLinesAsync(Path.Combine(root, "samples.csv"),
            new[] { "kv,kib,rtt_ms,sample,outcome,elapsed_ms,requests,received_bytes" }.Concat(results));
        Assert.All(results, line => Assert.Contains(",complete,", line));

        static async Task<string> Measure(string prefix, JsonObject[] chunks, int delay) =>
            prefix + await ReadCapacitySample(chunks, delay);
    }

    private static (string Id, byte[] Bytes) CapacityPayload(int revision, int size)
    {
        var payload = NpepProtocol.Parse(HomeworkBytes(revision).Bytes);
        var item = payload["items"]![0]!;
        item["content"] = "";
        item["content"] = new string('x', size - System.Text.Encoding.UTF8.GetByteCount(payload.ToJsonString()));
        var bytes = System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString());
        Assert.Equal(size, bytes.Length);
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        return (id, bytes);
    }

    [Fact]
    public async Task Last_chunk_edit_gets_one_fresh_large_read_without_mixing_snapshots()
    {
        var root = Environment.GetEnvironmentVariable("NPEP_HOMEWORK_CAPACITY");
        using var dir = new TestDirectory();
        var server = new FakeServer();
        var study = new HomeworkFixture();
        var original = CapacityPayload(1, 2097152);
        var revised = CapacityPayload(2, 2097152);
        int starts = 0, received = 0, requests = 0;
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/study-settings/homework", StringComparison.Ordinal))
                return await server.Send(request);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
            int index = body["index"]!.GetValue<int>();
            if (index == 0) starts++;
            Interlocked.Increment(ref requests);
            if (!string.IsNullOrEmpty(root)) await Task.Delay(500);
            if (index == 127 && starts == 1)
            {
                Assert.Equal(0, study.Applied);
                return await HomeworkReply(request, new(), "HOMEWORK_CHANGED", 409);
            }
            Interlocked.Add(ref received, 16384);
            return await HomeworkReply(request, HomeworkChunk(starts == 1 ? original : revised, index));
        }
        using (var paired = new NpepDevice(dir.Path, server.Api)) await server.ActivateAsync(paired);
        await using var runtime = new NpepRuntime(() => new(dir.Path, origin => new(origin, new Handler(Send))), "late-edit", Sample);
        await Until(() => runtime.Snapshot().Connection == "ONLINE");
        var input = new JsonObject { ["version"] = new string('a', 64), ["date"] = "2026-10-12" };
        var watch = Stopwatch.StartNew();
        await runtime.StudyHomeworkCycleAsync(study, input, default);
        watch.Stop();
        Assert.Equal(2, starts);
        Assert.Equal(256, requests);
        Assert.Equal(255 * 16384, received);
        Assert.Equal(1, study.Applied);
        Assert.Equal(revised.Id, study.AppliedId);
        if (!string.IsNullOrEmpty(root))
            await File.WriteAllTextAsync(Path.Combine(root, "late-edit.csv"),
                $"elapsed_ms,requests,discarded_bytes\n{watch.ElapsedMilliseconds},{requests},{received - revised.Bytes.Length}\n");
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("RATE_LIMITED")]
    [InlineData("AUTH_INVALID")]
    [InlineData("STUDY_NOT_APPLIED")]
    [InlineData("corrupt")]
    [InlineData("denied-first")]
    [InlineData("denied-last")]
    public async Task Concurrent_homework_chunks_only_restart_on_an_isolated_version_change(string scenario)
    {
        using var dir = new TestDirectory();
        var server = new FakeServer();
        var study = new HomeworkFixture();
        var original = CapacityPayload(1, 34 * 16384);
        var revised = CapacityPayload(2, 34 * 16384);
        var thirdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0, reads = 0;
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/study-settings/homework", StringComparison.Ordinal))
                return await server.Send(request);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
            int index = body["index"]!.GetValue<int>();
            Assert.Equal("Manual", body.Text("purpose"));
            Interlocked.Increment(ref reads);
            if (index == 0) Interlocked.Increment(ref starts);
            var source = starts == 1 ? original : revised;
            if (index != 0) Assert.Equal(source.Id, body.Text("snapshotId"));
            if (starts == 1 && index is >= 31 and <= 33)
            {
                if (index == 33) thirdEntered.SetResult();
                await thirdEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (index == 32)
                {
                    changed.SetResult();
                    return await HomeworkReply(request, new(), "HOMEWORK_CHANGED", 409);
                }
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (scenario is "denied-first" or "denied-last")
                {
                    bool denied = (index == 31) == (scenario == "denied-first");
                    return await HomeworkReply(request, new(), denied ? "AUTH_INVALID" : "RATE_LIMITED", denied ? 401 : 429);
                }
                if (index == 31 && scenario != "edit")
                {
                    if (scenario == "corrupt") return await HomeworkReply(request, HomeworkChunk(revised, index));
                    return await HomeworkReply(request, new(), scenario, scenario switch
                    {
                        "RATE_LIMITED" => 429, "AUTH_INVALID" => 401, _ => 409
                    });
                }
            }
            return await HomeworkReply(request, HomeworkChunk(source, index));
        }
        using (var paired = new NpepDevice(dir.Path, server.Api)) await server.ActivateAsync(paired);
        await using var runtime = new NpepRuntime(() => new(dir.Path, origin => new(origin, new Handler(Send))), "batch", Sample);
        await Until(() => runtime.Snapshot().Connection == "ONLINE");
        var input = new JsonObject { ["version"] = new string('a', 64), ["date"] = "2026-10-12", ["purpose"] = "Manual" };
        Task Run() => runtime.StudyHomeworkCycleAsync(study, input, default);
        if (scenario == "edit")
        {
            await Run();
            Assert.Equal(2, starts);
            Assert.Equal(68, reads);
            Assert.Equal(1, study.Applied);
            Assert.Equal(revised.Id, study.AppliedId);
        }
        else
        {
            var error = await Assert.ThrowsAsync<NpepException>(Run);
            Assert.Equal(scenario switch
            {
                "corrupt" => "INVALID_RESPONSE",
                "denied-first" or "denied-last" => "AUTH_INVALID",
                _ => scenario
            }, error.Code);
            Assert.Equal(1, starts);
            Assert.Equal(34, reads);
            Assert.Equal(0, study.Applied);
        }
    }

    private static async Task<string> ReadCapacitySample(JsonObject[] chunks, int delay)
    {
        using var dir = new TestDirectory();
        var server = new FakeServer();
        var study = new HomeworkFixture();
        int sent = 0, received = 0;
        var snapshot = chunks[0].Text("snapshotId");
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/study-settings/homework", StringComparison.Ordinal))
                return await server.Send(request);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
            int index = body["index"]!.GetValue<int>();
            Assert.Equal(index == 0 ? null : snapshot, body["snapshotId"]?.GetValue<string>());
            Interlocked.Increment(ref sent);
            await Task.Delay(delay);
            var part = chunks[index].Copy();
            Interlocked.Add(ref received, Convert.FromBase64String(part.Text("data")).Length);
            return await HomeworkReply(request, part);
        }
        using (var device = new NpepDevice(dir.Path, server.Api)) await server.ActivateAsync(device);
        await using var runtime = new NpepRuntime(() => new(dir.Path, origin => new(origin, new Handler(Send))), "capacity", Sample);
        await Until(() => runtime.Snapshot().Connection == "ONLINE", TimeSpan.FromSeconds(16));
        var input = new JsonObject { ["version"] = new string('a', 64), ["date"] = "2026-10-12" };
        var watch = Stopwatch.StartNew();
        string result = "complete";
        try { await runtime.StudyHomeworkCycleAsync(study, input, default); }
        catch (OperationCanceledException) when (delay > 0) { result = "timeout"; }
        watch.Stop();
        if (result == "complete")
        {
            Assert.Equal(1, study.Applied);
            Assert.Equal(snapshot, study.AppliedId);
            Assert.Equal(chunks.Length, sent);
        }
        else Assert.Equal(0, study.Applied);
        return $"{result},{watch.ElapsedMilliseconds},{sent},{received}";
    }
}
