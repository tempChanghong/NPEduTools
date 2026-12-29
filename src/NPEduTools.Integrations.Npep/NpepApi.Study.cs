using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepApi
{
    internal Task<JsonObject> StudyPresentationAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepStudyProtocol.Validate("presentationRequest", body);
        return StudyAsync("device/study-settings/presentation", "presentationResponse", bearer, body, token, "0.13", 1);
    }
    internal Task<JsonObject> StudyHomeworkAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepStudyProtocol.Validate("homeworkRequest", body);
        return StudyAsync("device/study-settings/homework", "homeworkChunk", bearer, body, token, "0.12");
    }
    internal Task<JsonObject> StudySettingsAsync(string bearer, CancellationToken token) => StudyAsync("device/study-settings", "configuration", bearer, null, token);
    internal Task<JsonObject> StudyReceiptAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepStudyProtocol.Validate("receiptRequest", body);
        return StudyAsync("device/study-settings/receipt", "receiptResponse", bearer, body, token);
    }
    internal Task<JsonObject> StudyExecutionAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepStudyProtocol.Validate("executionRequest", body);
        return StudyAsync("device/study-settings/execution", "executionResponse", bearer, body, token);
    }
    internal Task<JsonObject> StudyResumeAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepStudyProtocol.Validate("resumeExchangeRequest", body);
        return StudyAsync("device/study-settings/resume-exchange", "resumeExchangeResponse", bearer, body, token, "0.11");
    }
    private async Task<JsonObject> StudyAsync(string path, string definition, string bearer, JsonObject? body, CancellationToken token, string version = "0.10", int deadlineSeconds = 8, int requestLimit = 65536, bool seatingSequence = false)
    {
        string requestId = body?.Text("requestId") ?? NpepProtocol.Id();
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Add("X-NPEP-Version", version); request.Headers.Add("X-Request-Id", requestId);
        if (seatingSequence) request.Headers.Add("X-NPEP-Seating-Sequence", "1");
        if (body is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body.ToJsonString());
            if (bytes.Length > requestLimit) throw new NpepException("PAYLOAD_TOO_LARGE");
            request.Content = new ByteArrayContent(bytes); request.Content.Headers.ContentType = new("application/json");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(deadlineSeconds));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        int status = (int)response.StatusCode;
        // Homework chunks are read-only despite using POST. Never follow Location or
        // retry a receipt, grant or command on the strength of an unreadable reply.
        bool snapshotRead = definition is "configuration" or "homeworkChunk";
        if (status is >= 300 and < 400)
            throw snapshotRead ? new NpepException("TEMPORARILY_UNAVAILABLE", status, RetryAfterSeconds(response))
                : new NpepException("REDIRECT_REJECTED");
        if (status is 404 or 426) throw new NpepException(version == "0.14" ? "STUDY_SEATING_UNSUPPORTED" : version == "0.13" ? "STUDY_PRESENTATION_UNSUPPORTED" : version == "0.12" ? "STUDY_HOMEWORK_UNSUPPORTED" : version == "0.11" ? "STUDY_RESUME_UNSUPPORTED" : "STUDY_UNSUPPORTED", status);
        JsonObject envelope;
        try { envelope = await ReadEnvelopeAsync(response, 65536, deadline.Token, request, retryUnreadableBody: snapshotRead); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && status is 401 or 403 or 429 or >= 500 and <= 599)
        { throw UnreadableResponse(response); }
        if (envelope.Text("protocolVersion") != version || envelope.Text("requestId") != requestId) throw new NpepException("INVALID_RESPONSE");
        if (!response.IsSuccessStatusCode)
        {
            var error = envelope["error"]!.AsObject();
            string code = error.Text("code");
            throw new NpepException(code.Length <= 100 ? code : "INVALID_RESPONSE", status,
                RetryAfterSeconds(response, error["retryAfterSeconds"]?.GetValue<int>()));
        }
        if (envelope.Count != 4 || !envelope.ContainsKey("serverTime") || envelope["data"] is not JsonObject data) throw new NpepException("INVALID_RESPONSE");
        if (version == "0.14") NpepSeatingProtocol.Validate(definition, data); else NpepStudyProtocol.Validate(definition, data); return data.Copy();
    }
}

public sealed partial class NpepDevice
{
    internal Task<JsonObject?> StudyPresentationAsync(JsonObject context, Func<JsonObject?> observe, CancellationToken token) =>
        WithBoundSchoolConnectionAsync<JsonObject?>(token, async (api, bearer, requireCurrent) =>
        {
            // Sample after capturing the connection, then reserve the entire 1s HTTP budget.
            // A queued old visible sample must not become a fresh server-side claim.
            if (observe() is not { } body) return null;
            var status = body["status"]!.AsObject(); int remaining = Math.Max(0, status["remainingMs"]!.GetValue<int>() - 1000);
            if (remaining == 0 && status.Text("state") is "Visible" or "Hidden")
            { status["state"] = "Unknown"; status["reason"] = "APP_STALE"; status["appInstanceId"] = null; status["pulse"] = null; }
            status["remainingMs"] = remaining;
            requireCurrent();
            return await api.StudyPresentationAsync(bearer, body, token);
        }, studyContext: context);
    internal Task<JsonObject> StudyHomeworkAsync(JsonObject body, CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, _) => api.StudyHomeworkAsync(bearer, body, token),
            studyContext: body["context"]?.AsObject() ?? throw new NpepException("INVALID_REQUEST"),
            group: body["index"]!.GetValue<int>() == 0 ? NpepGroup.HomeworkStart : NpepGroup.HomeworkChunks);
    internal Task<JsonObject> StudyResumeAsync(JsonObject context, JsonObject body, Action requireOriginalConnection, CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, requireCurrent) =>
        {
            requireOriginalConnection();
            requireCurrent();
            return api.StudyResumeAsync(bearer, body, token);
        }, studyContext: context);
    internal Task<JsonObject> StudyExecutionAsync(JsonObject context, JsonObject body, Action requireOriginalConnection, CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, requireCurrent) =>
        {
            requireOriginalConnection();
            requireCurrent();
            return api.StudyExecutionAsync(bearer, body, token);
        }, studyContext: context);
    internal Task<JsonObject> StudyAsync(JsonObject context, JsonObject? receipt, CancellationToken token, Action? requireOriginalConnection = null) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, requireCurrent) =>
        {
            requireOriginalConnection?.Invoke();
            requireCurrent();
            return receipt is null ? api.StudySettingsAsync(bearer, token) : api.StudyReceiptAsync(bearer, receipt, token);
        }, studyContext: context);
}
