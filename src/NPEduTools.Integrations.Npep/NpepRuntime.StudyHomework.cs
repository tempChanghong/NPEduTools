using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepRuntime
{
    private Task _studyHomeworkLoop = Task.CompletedTask;
    private void InitializeStudyHomework(INpepStudySettings study)
    {
        _studyHomeworkLoop = Task.Run(async () =>
        {
            string? lastRequest = null;
            long lastAt = 0;
            double delay = 30;
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var request = study.StudyHomeworkRequest();
                    if (Snapshot() is { State: "ACTIVE", Connection: "ONLINE", ReportingPaused: false, Busy: false } state && request is not null)
                    {
                        string key = state.Revision + ":" + request.ToJsonString();
                        if ((key != lastRequest || _receiptTime.GetElapsedTime(lastAt).TotalSeconds >= delay) &&
                            !_device!.Cooling(NpepGroup.HomeworkStart) && !_device.Cooling(NpepGroup.HomeworkChunks))
                        {
                            lastRequest = key; lastAt = _receiptTime.GetTimestamp(); delay = 30;
                            try { await StudyHomeworkCycleAsync(study, request, _lifetime.Token); }
                            catch (Exception e) when (!_lifetime.IsCancellationRequested && (Handled(e) || e is InvalidDataException or FormatException))
                            {
                                lock (_sync)
                                {
                                    if (_state.Revision == state.Revision)
                                    {
                                        bool temporary = TransientStudyExchangeFailure(e);
                                        if (temporary || e is NpepException { Status: 409, Code: "HOMEWORK_CHANGED" })
                                        {
                                            lastAt = _receiptTime.GetTimestamp();
                                            delay = Math.Max(6, (e as NpepException)?.RetryAfterSeconds ?? 0);
                                        }
                                        study.StudyHomeworkFailed(temporary ? "HOMEWORK_REFRESH_UNAVAILABLE" :
                                            e is NpepException n ? n.Code : "HOMEWORK_OFFLINE");
                                    }
                                }
                            }
                        }
                    }
                    else { lastRequest = null; study.StudyHomeworkFailed("HOMEWORK_OFFLINE"); }
                    await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        });
    }
    // Observe every in-flight response before restarting. WhenAll alone throws only one
    // failure, which could hide an authorization denial behind a stale chunk or a 429.
    private static async Task<T[]> ReadHomeworkBatchAsync<T>(Task<T>[] tasks)
    {
        static int Priority(Exception error) => error switch
        {
            NpepException { Status: 401 or 403 } => 0,
            NpepException { Status: 409, Code: "HOMEWORK_CHANGED" } => 4,
            NpepException { Status: 429 } => 2,
            _ when TransientStudyExchangeFailure(error) => 3,
            _ => 1
        };

        var batch = Task.WhenAll(tasks);
        try { return await batch; }
        catch when (batch.Exception is not null)
        {
            var failure = batch.Exception.InnerExceptions.MinBy(Priority)!;
            if (Priority(failure) == 4 && tasks.Any(task => task.IsCanceled))
                throw new OperationCanceledException();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            throw;
        }
    }

    internal async Task StudyHomeworkCycleAsync(INpepStudySettings study, JsonObject request, CancellationToken token)
    {
        long revision = Snapshot().Revision;
        var context = await StudyContextAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(30));
        async Task RequireOriginalConnectionAsync()
        {
            await RequireStudyContextAsync(context, deadline.Token);
            if (Snapshot().Revision != revision) throw new NpepException("SESSION_SUPERSEDED");
        }

        async Task<(string Id, int Count, byte[] Bytes)> Fetch(int index, string? expectedId, int expectedCount)
        {
            var body = new JsonObject { ["requestId"] = NpepProtocol.Id(), ["context"] = context.Copy(),
                ["version"] = request["version"]!.DeepClone(), ["date"] = request["date"]!.DeepClone(), ["snapshotId"] = expectedId, ["index"] = index };
            if (request["purpose"] is { } purpose) body["purpose"] = purpose.DeepClone();
            var reply = await _device!.StudyHomeworkAsync(body, deadline.Token);
            string id = reply.Text("snapshotId");
            if (reply["count"] is not JsonValue value || !value.TryGetValue<int>(out int count))
                throw new NpepException("INVALID_RESPONSE");
            if (reply.Number("index") != index || count is < 1 or > 128 ||
                expectedId is not null && (id != expectedId || count != expectedCount))
                throw new NpepException("INVALID_RESPONSE");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(reply.Text("data")); }
            catch (FormatException) { throw new NpepException("INVALID_RESPONSE"); }
            if (bytes.Length is <= 0 or > 16384 || index < count - 1 && bytes.Length != 16384)
                throw new NpepException("INVALID_RESPONSE");
            return (id, count, bytes);
        }

        bool canRestart = true;
        while (true)
        {
            await RequireOriginalConnectionAsync();
            var (snapshot, count, first) = await Fetch(0, null, 0);
            await RequireOriginalConnectionAsync();
            using var buffer = new MemoryStream(count * 16384);
            buffer.Write(first);
            // Keep routine reads serial. At 500 ms per round trip, 128 chunks take 44 rounds at width three.
            int width = count > 32 ? 3 : 1;
            try
            {
                for (int start = 1; start < count; start += width)
                {
                    var tasks = Enumerable.Range(start, Math.Min(width, count - start))
                        .Select(index => Fetch(index, snapshot, count)).ToArray();
                    var parts = await ReadHomeworkBatchAsync(tasks);
                    await RequireOriginalConnectionAsync();
                    foreach (var part in parts) buffer.Write(part.Bytes);
                }
            }
            catch (NpepException e) when (canRestart && e is { Status: 409, Code: "HOMEWORK_CHANGED" })
            {
                canRestart = false;
                // A late edit can cost almost a complete large transfer. Grant only one more bounded attempt.
                if (width > 1) deadline.CancelAfter(TimeSpan.FromSeconds(30));
                continue;
            }

            var complete = buffer.ToArray();
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(complete)) != snapshot) throw new NpepException("INVALID_RESPONSE");
            var payload = NpepProtocol.Parse(complete); NpepStudyProtocol.Validate("homeworkSnapshot", payload);
            if (payload.Text("version") != request.Text("version") || payload.Text("date") != request.Text("date")) throw new NpepException("INVALID_RESPONSE");
            lock (_sync)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (Snapshot() is not { State: "ACTIVE", Connection: "ONLINE", ReportingPaused: false, Busy: false } current || current.Revision != revision)
                    throw new NpepException("SESSION_SUPERSEDED");
                study.ApplyStudyHomework(payload, complete, snapshot);
            }
            return;
        }
    }
}
