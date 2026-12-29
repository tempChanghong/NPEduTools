using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepDevice : IDisposable
{
    private readonly NpepVault _vault;
    private readonly Func<string, NpepApi> _factory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile JsonObject? _saved;
    private readonly JsonObject? _legacyRecoveryCandidate;
    private JsonObject? _sessionRequest;
    private volatile JsonObject? _session;
    private readonly string _runId = NpepProtocol.Id();
    private long _sequence;
    private volatile bool _suspended;
    internal string DataDirectory { get; }
    internal Action<NPEduTools.Contracts.NpepConnectionEvent>? Observation { get; set; }
    public NpepDevice(string directory) : this(directory, origin => new(origin)) { }
    internal NpepDevice(string directory, Func<string, NpepApi> factory)
    {
        DataDirectory = Path.GetFullPath(directory);
        _vault = new(directory);
        try
        {
            _saved = _vault.Load();
            _suspended = _saved?.Text("stage") is "SUSPENDED" or "UNPAIRING";
            if (_saved?.Text("stage") == "ACTIVE") _legacyRecoveryCandidate = _saved.Copy();
        }
        catch { _vault.Dispose(); throw; }
        _factory = factory;
    }

    // Only this explicitly redacted view can be printed by a caller.
    public JsonObject View()
    {
        var saved = _saved;
        var stage = saved?["stage"]?.GetValue<string>();
        bool showTarget = stage is "CREATING" or "PENDING" or "APPROVED" or "CONFIRMING";
        var view = new JsonObject
        {
            ["state"] = stage ?? "UNPAIRED",
            ["origin"] = saved?["origin"]?.DeepClone(),
            ["pairing"] = saved?["pairing"]?.DeepClone(),
            ["approval"] = saved?["approval"]?.DeepClone(),
            ["registration"] = saved?["registration"]?.DeepClone(),
            ["pairingSource"] = saved?["source"]?.DeepClone(),
            ["reportingPaused"] = saved?["reportingPaused"]?.DeepClone() ?? JsonValue.Create(false),
            ["suspended"] = _suspended
        };
        if (showTarget && saved?["requestedBindingId"] is JsonNode binding)
        {
            view["replacementTarget"] = new JsonObject { ["screenBindingId"] = binding.DeepClone(),
                ["screenName"] = saved["requestedScreenName"]?.DeepClone(), ["deviceName"] = saved["create"]?["deviceName"]?.DeepClone() };
            view["requestedServer"] = saved["info"]?.DeepClone();
        }
        if (stage == "SUSPENDED")
        {
            if (saved?["suspensionCode"] is JsonValue reason) view["suspensionCode"] = reason.DeepClone();
            if (saved?["refusedRequestId"] is JsonValue request) view["refusedRequestId"] = request.DeepClone();
        }
        if (saved?["pairingError"] is JsonNode error) view["pairingError"] = error.DeepClone();
        return view;
    }
    private void Save(JsonObject next)
    {
        bool newRegistration = next["registration"] is not null && !JsonNode.DeepEquals(next["registration"], _saved?["registration"]);
        string? nextStage = next["stage"]?.GetValue<string>();
        bool stateChanges = (nextStage is "CONFIRMING" or "UNPAIRING" or "SUSPENDED") && _saved?["stage"]?.GetValue<string>() != nextStage;
        if (newRegistration || stateChanges) BeforeUninstallBindingChange?.Invoke(UninstallBindingView(next));
        _vault.Save(next);
        _saved = next;
    }

    private static JsonObject UninstallBindingView(JsonObject saved) => new()
    {
        ["state"] = saved["stage"]?.DeepClone(), ["origin"] = saved["origin"]?.DeepClone(),
        ["registration"] = saved["registration"]?.DeepClone()
    };
    private JsonObject Required() => _saved ?? throw new NpepException("NOT_PAIRED");
    private string PairBearer => "npepp1." + ((JsonObject)Required()["pairing"]!).Text("pairingId") + "." + Required().Text("pairingSecret");
    private string DeviceBearer => "npep1." + Required().Text("credentialId") + "." + Required().Text("deviceSecret");
    private NpepApi Api() => Api(Required().Text("origin"));
    private NpepApi Api(string origin) { var api = _factory(origin); api.Observation = Observation; return api; }
    private JsonObject IdentityBody()
    {
        var body = NpepProtocol.Body();
        var info = (JsonObject)Required()["info"]!;
        body["serverInstanceId"] = info["serverInstanceId"]!.DeepClone();
        body["deploymentEpoch"] = info["deploymentEpoch"]!.DeepClone();
        return body;
    }
    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task<JsonObject> InspectServerAsync(string origin, CancellationToken token = default)
    {
        using var api = Api(origin);
        return await api.SendAsync("info", "infoResponse", token: token);
    }

    public async Task<JsonObject> BeginAsync(string origin, JsonObject confirmedInfo, string deviceName, string appVersion, CancellationToken token = default)
        => await BeginCoreAsync(origin, confirmedInfo, deviceName, appVersion, null, token);

    public async Task<JsonObject> ClaimScreenPairingAsync(string origin, JsonObject confirmedInfo, string deviceName, string appVersion, string userCode, CancellationToken token = default)
        => await BeginCoreAsync(origin, confirmedInfo, deviceName, appVersion, userCode, token);

    private async Task<JsonObject> BeginCoreAsync(string origin, JsonObject confirmedInfo, string deviceName, string appVersion, string? userCode, CancellationToken token,
        string? classBinding = null, string? managementSecret = null, string? expectedSchool = null, string? expectedClass = null,
        string? screenName = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_saved is not null) throw new NpepException("PAIRING_ALREADY_EXISTS");
            _suspended = false; _sessionRequest = null; _session = null; _sequence = 0;
            using var api = Api(origin);
            NpepProtocol.Validate("info", confirmedInfo);
            var actual = await api.SendAsync("info", "infoResponse", token: token);
            if (!NpepProtocol.Equal(actual, confirmedInfo)) throw new NpepException("INSTANCE_MISMATCH");
            string secret = Secret();
            var request = NpepProtocol.Body();
            request["serverInstanceId"] = actual["serverInstanceId"]!.DeepClone();
            request["deploymentEpoch"] = actual["deploymentEpoch"]!.DeepClone();
            request["installationId"] = NpepProtocol.Id();
            request["deviceName"] = deviceName; request["appVersion"] = appVersion;
            request["pairingSecret"] = secret;
            request["requestedCapabilities"] = new JsonArray("device.status");
            if (userCode is not null) request["userCode"] = userCode;
            if(classBinding is not null)request["screenBindingId"]=classBinding;
            if(managementSecret is not null)
            {
                if(new Uri(api.Origin).Scheme!="https" && !new Uri(api.Origin).IsLoopback)throw new NpepException("HTTPS_REQUIRED");
                request["secret"]=managementSecret;
            }
            NpepProtocol.Validate(classBinding is not null ? managementSecret is null ? "applyClassPairing" : "passwordClassPairing" : userCode is null ? "createPairing" : "claimScreenPairing", request);
            Save(new() { ["stage"] = "CREATING", ["origin"] = api.Origin, ["info"] = actual.Copy(),
                ["create"] = request, ["pairingSecret"] = secret, ["requestedBindingId"]=classBinding,
                ["requestedSchoolId"] = expectedSchool, ["requestedClassId"] = expectedClass, ["requestedScreenName"] = screenName,
                ["source"] = classBinding is not null ? managementSecret is null ? "CLASS_APPLY" : "CLASS_PASSWORD" : userCode is null ? "ADMIN" : "SCREEN" });
            return await ResumeCreateCoreAsync(token);
        }
        finally { _gate.Release(); }
    }
    internal async Task RequestReplacementAsync(NpepCommand command, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var saved = Required();
            string? error = saved["pairingError"]?.GetValue<string>();
            string? source = saved["source"]?.GetValue<string>();
            bool matchedRejection = (source is "CLASS_PASSWORD" or "CLASS_APPLY" && error == "BINDING_OCCUPIED") ||
                (source == "REPLACEMENT" && error == "MANAGEMENT_SECRET_INVALID");
            if (saved.Text("stage") != "CREATING" || !matchedRejection || command.Action != "replacement-class" || !NpepContract.Valid(command) ||
                NpepApi.ValidateOrigin(command.Origin!) != saved.Text("origin") || command.DeviceName != saved["create"]!.AsObject().Text("deviceName") ||
                command.ScreenBindingId != saved["requestedBindingId"]?.GetValue<string>() ||
                command.ServerInstanceId != saved["info"]!.AsObject().Text("serverInstanceId") ||
                command.DeploymentEpoch != saved["info"]!.AsObject().Text("deploymentEpoch"))
                throw new NpepException("LOCAL_CONFIRMATION_REQUIRED");
            var origin = new Uri(saved.Text("origin"));
            if (origin.Scheme != "https" && !origin.IsLoopback) throw new NpepException("HTTPS_REQUIRED");
            // Replace only a definitively rejected candidate. A lost reply must replay the original operation.
            var next = saved.Copy();
            var body = next["create"]!.AsObject();
            body["requestId"] = NpepProtocol.Id();
            body["secret"] = command.ManagementSecret;
            string secret = Secret();
            body["pairingSecret"] = secret;
            next["pairingSecret"] = secret;
            next["source"] = "REPLACEMENT";
            next.Remove("pairingError");
            NpepProtocol.Validate("passwordClassPairing", body);
            Save(next);
            await ResumeCreateCoreAsync(token);
        }
        finally { _gate.Release(); }
    }
    public async Task<JsonObject> ResumeCreateAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try { return await ResumeCreateCoreAsync(token); }
        finally { _gate.Release(); }
    }
    private async Task<JsonObject> ResumeCreateCoreAsync(CancellationToken token)
    {
        if (Required().Text("stage") != "CREATING") throw new NpepException("PAIRING_STATE_CONFLICT");
        using var api = Api();
        string source=Required()["source"]?.GetValue<string>()??"ADMIN";
        if (source == "REPLACEMENT" && Required()["pairingError"]?.GetValue<string>() == "MANAGEMENT_SECRET_INVALID")
            throw new NpepException("MANAGEMENT_SECRET_INVALID", 403);
        if (Required().ContainsKey("pairingError"))
        {
            var retry = Required().Copy();
            retry.Remove("pairingError");
            Save(retry);
        }
        var body = Required()["create"]!.AsObject();
        JsonObject pairing;
        try
        {
            if (source == "REPLACEMENT")
            {
                NpepProtocol.Validate("passwordClassPairing", body);
                pairing = await api.SchoolManagementAsync(null, "pairings/replacement", body, token);
                NpepProtocol.Validate("createdPairing", pairing);
            }
            else
            {
                string path=source switch{"SCREEN"=>"pairings/claim","CLASS_APPLY"=>"pairings/apply","CLASS_PASSWORD"=>"pairings/password",_=>"pairings"};
                string definition=source switch{"SCREEN"=>"claimScreenPairing","CLASS_APPLY"=>"applyClassPairing","CLASS_PASSWORD"=>"passwordClassPairing",_=>"createPairing"};
                pairing = await api.SendAsync(path,"createdPairingResponse",body,definition,token:token);
            }
        }
        catch (NpepException e) when ((source is "CLASS_APPLY" or "CLASS_PASSWORD" && e is { Code: "BINDING_OCCUPIED", Status: 409 }) ||
            (source == "REPLACEMENT" && (e is {Code: "MANAGEMENT_SECRET_INVALID", Status: 403} || e.Code == "REPLACEMENT_UNSUPPORTED")))
        {
            var rejected = Required().Copy();
            rejected["pairingError"] = e.Code;
            if (e.Code == "MANAGEMENT_SECRET_INVALID") rejected["create"]!.AsObject().Remove("secret");
            Save(rejected);
            throw;
        }
        var next = Required().Copy(); next["pairing"] = pairing; next["stage"] = "PENDING"; next["create"]!.AsObject().Remove("secret"); Save(next);
        return View();
    }
    public async Task<JsonObject> PollApprovalAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (Required().Text("stage") is not ("PENDING" or "APPROVED")) throw new NpepException("PAIRING_STATE_CONFLICT");
            using var api = Api();
            string pairingId = ((JsonObject)Required()["pairing"]!).Text("pairingId");
            var response = await api.SendAsync("pairings/" + pairingId, "pairing", bearer: PairBearer, token: token);
            if (response.Text("pairingId") != pairingId) throw new NpepException("INVALID_RESPONSE");
            if (response.Text("state") == "ACTIVATED") throw new NpepException("PAIRING_STATE_CONFLICT");
            if (response.Text("state") == "CANCELLED")
            {
                var stopped = Required().Copy();
                stopped.Remove("approval");
                stopped["stage"] = "PENDING";
                stopped["pairingError"] = "PAIRING_CANCELLED";
                Save(stopped);
                throw new NpepException("PAIRING_CANCELLED");
            }
            if (response.Text("state") == "APPROVED")
            {
                if (Required()["source"]?.GetValue<string>() == "REPLACEMENT") CheckRequestedTarget(response);
                if (_saved?["approval"] is JsonObject approved)
                {
                    if (!NpepProtocol.Equal(approved, response)) throw new NpepException("BINDING_CHANGED");
                    return View();
                }
                var next = Required().Copy(); next["approval"] = response; next["stage"] = "APPROVED"; Save(next);
            }
            return View();
        }
        finally { _gate.Release(); }
    }
    public async Task<JsonObject> ConfirmAsync(string locallyConfirmedApprovalId, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (Required().Text("stage") != "APPROVED" || ((JsonObject)Required()["approval"]!).Text("approvalId") != locallyConfirmedApprovalId)
                throw new NpepException("LOCAL_CONFIRMATION_REQUIRED");
            var approval = Required()["approval"]!.AsObject();
            CheckRequestedTarget(approval);
            var body = IdentityBody(); body["approvalId"] = locallyConfirmedApprovalId;
            body["credentialId"] = NpepProtocol.Id(); body["deviceSecret"] = Secret();
            var next = Required().Copy(); next["confirm"] = body; next["credentialId"] = body["credentialId"]!.DeepClone();
            next["deviceSecret"] = body["deviceSecret"]!.DeepClone(); next["stage"] = "CONFIRMING";
            Save(next); // Durable candidate BEFORE the first network attempt.
            return await SubmitConfirmCoreAsync(token);
        }
        finally { _gate.Release(); }
    }
    private void CheckRequestedTarget(JsonObject approval)
    {
        var saved = Required();
        if ((saved["requestedBindingId"] is JsonNode binding && !JsonNode.DeepEquals(binding, approval["screenBindingId"])) ||
            (saved["requestedSchoolId"] is JsonNode school && !JsonNode.DeepEquals(school, approval["schoolId"])) ||
            (saved["requestedClassId"] is JsonNode room && !JsonNode.DeepEquals(room, approval["administrativeClassId"])))
            throw new NpepException("BINDING_CHANGED");
    }
    private async Task<JsonObject> SubmitConfirmCoreAsync(CancellationToken token)
    {
        using var api = Api();
        var registered = await api.SendAsync("pairings/" + ((JsonObject)Required()["pairing"]!).Text("pairingId") + "/confirm",
            "registrationResponse", (JsonObject)Required()["confirm"]!, "confirmPairing", PairBearer, token);
        Activate(registered);
        return View();
    }
    public async Task<JsonObject> RecoverConfirmationAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (Required().Text("stage") != "CONFIRMING") throw new NpepException("PAIRING_STATE_CONFLICT");
            using var api = Api();
            try
            {
                var registered = await api.SendAsync("device/me", "registrationResponse", bearer: DeviceBearer, token: token);
                Activate(registered); return View();
            }
            catch (NpepException e) when (e.Status == 401)
            {
                // A first 401 may race the original transaction. Keep the candidate; only resend identical confirm.
                return await SubmitConfirmCoreAsync(token);
            }
        }
        finally { _gate.Release(); }
    }
    private void CheckRegistration(JsonObject registered)
    {
        var info = (JsonObject)Required()["info"]!;
        var approval = (JsonObject)Required()["approval"]!;
        if (registered.Text("serverInstanceId") != info.Text("serverInstanceId") || registered.Text("deploymentEpoch") != info.Text("deploymentEpoch")) throw new NpepException("INSTANCE_MISMATCH");
        if (registered.Text("installationId") != ((JsonObject)Required()["create"]!).Text("installationId")) throw new NpepException("BINDING_CHANGED");
        foreach (var field in new[] { "schoolId", "administrativeClassId", "screenBindingId", "bindingRevision", "capabilities" })
            if (!NpepProtocol.Equal(registered[field], approval[field])) throw new NpepException("BINDING_CHANGED");
        if (Required()["registration"] is JsonObject prior)
            foreach (var field in new[] { "deviceId", "credentialGeneration", "credentialExpiresAt" })
                if (!NpepProtocol.Equal(registered[field], prior[field])) throw new NpepException("BINDING_CHANGED");
    }
    private void Activate(JsonObject registered)
    {
        CheckRegistration(registered);
        var next = Required().Copy(); next["registration"] = registered; next["stage"] = "ACTIVE";
        next.Remove("pairingSecret"); next.Remove("confirm");
        ((JsonObject)next["create"]!).Remove("pairingSecret");
        Save(next);
    }
    public async Task SetReportingPausedAsync(bool paused, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (Required().Text("stage") != "ACTIVE") throw new NpepException("DEVICE_SUSPENDED");
            var next = Required().Copy(); next["reportingPaused"] = paused; Save(next);
        }
        finally { _gate.Release(); }
    }
    public async Task<JsonObject> OpenSessionAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_suspended || Required().Text("stage") != "ACTIVE" || Required()["reportingPaused"]?.GetValue<bool>() == true) throw new NpepException("DEVICE_SUSPENDED");
            if (_session is not null) return _session.Copy();
            using var api = Api();
            if (_sessionRequest is null)
            {
                var registration = await api.SendDeviceLinkAsync("device/me", "registrationResponse", DeviceBearer, token);
                CheckRegistration(registration);
                if (registration.Number("statusEpoch") == NpepProtocol.MaxInteger) throw new NpepException("SESSION_EPOCH_EXHAUSTED");
                var body = IdentityBody(); body["runId"] = _runId; body["expectedStatusEpoch"] = registration["statusEpoch"]!.DeepClone();
                _sessionRequest = body;
            }
            var session = await api.SendDeviceLinkAsync("device/sessions", "sessionResponse", DeviceBearer, token, _sessionRequest, "openSession");
            if (session.Text("runId") != _runId || session.Number("statusEpoch") != _sessionRequest.Number("expectedStatusEpoch") + 1) throw new NpepException("INVALID_RESPONSE");
            _session = session; return session.Copy();
        }
        catch (NpepException e) { SuspendIfTerminal(e); throw; }
        finally { _gate.Release(); }
    }
    public Task<JsonObject> ReportAsync(NpepSample sample, CancellationToken token = default)
        => ReportCoreAsync(sample.Status.Copy(), () => sample.AgeMs, token);
    internal Task<JsonObject> ReportAsync(Func<NpepSample> observe, CancellationToken token = default)
        => ReportCoreAsync(null, null, token, observe);
    internal Task<JsonObject> ReportAsync(JsonObject sampledStatus, int sampleAgeMs, CancellationToken token = default)
        => ReportCoreAsync(sampledStatus.Copy(), () => sampleAgeMs, token);
    private async Task<JsonObject> ReportCoreAsync(JsonObject? sampledStatus, Func<int>? sampleAgeMs, CancellationToken token, Func<NpepSample>? observe = null)
    {
        long queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await _gate.WaitAsync(token);
        try
        {
            long queuedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            if (queuedMs >= 2000) Observation?.Invoke(new(Guid.NewGuid(), DateTimeOffset.UtcNow, "QueueWait", "Status", null, null, null, queuedMs, null));
            if (_suspended || _session is null || Required().Text("stage") != "ACTIVE" || Required()["reportingPaused"]?.GetValue<bool>() == true) throw new NpepException("DEVICE_SUSPENDED");
            if (_sequence == NpepProtocol.MaxInteger) throw new NpepException("SEQUENCE_EXHAUSTED");
            var body = IdentityBody(); body["sessionId"] = _session["sessionId"]!.DeepClone(); body["statusEpoch"] = _session["statusEpoch"]!.DeepClone();
            // Only the live reporter samples after queueing. Already taken CLI samples retain
            // their original age; a slow local observation must still fail the five-second limit.
            var current = observe?.Invoke();
            int age = current?.AgeMs ?? sampleAgeMs!();
            if (age is < 0 or > 5000) throw new NpepException("SAMPLE_TOO_OLD");
            body["sequence"] = ++_sequence; body["sampleAgeMs"] = age; body["status"] = (current?.Status ?? sampledStatus!).Copy();
            using var api = Api();
            var receipt = await api.SendDeviceLinkAsync("device/status", "statusReceiptResponse", DeviceBearer, token, body, "reportStatus");
            if (receipt.Number("acceptedSequence") != _sequence) throw new NpepException("INVALID_RESPONSE");
            return receipt;
        }
        catch (NpepException e) { SuspendIfTerminal(e); throw; }
        finally { _gate.Release(); }
    }
    private void SuspendIfTerminal(NpepException error)
    {
        if (TerminalConnectionError(error))
        {
            _suspended = true;
            var next = Required().Copy();
            next["stage"] = "SUSPENDED";
            // Keep only a known reason and a locally generated request ID. Never store a gateway body.
            if (error.Code is "AUTH_INVALID" or "CREDENTIAL_EXPIRED" or "CREDENTIAL_REVOKED" or "DEVICE_REVOKED" or "DEVICE_SUSPENDED")
                next["suspensionCode"] = error.Code;
            if (error.RefusedRequestId is Guid id) next["refusedRequestId"] = id.ToString("D");
            Save(next);
        }
    }
    internal static bool TerminalConnectionError(NpepException error) => error.Status is 401 or 403 or 426 ||
        error.Code is "AUTH_INVALID" or "CREDENTIAL_EXPIRED" or "INSTANCE_MISMATCH" or "BINDING_CHANGED" or "SESSION_SUPERSEDED" or "REVISION_CONFLICT" or "SEQUENCE_CONFLICT" or "STALE_SEQUENCE" or "INVALID_RESPONSE" or "REDIRECT_REJECTED" or "SEQUENCE_EXHAUSTED" or "SESSION_EPOCH_EXHAUSTED" ||
        error.Code == "DEVICE_SUSPENDED" && error.Status > 0;
    public async Task<string> UnpairAsync(CancellationToken token = default, bool requireSchoolRelease = false)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (requireSchoolRelease && _saved?["registration"] is JsonObject original)
            {
                using var api = Api();
                var body = NpepProtocol.Body();
                body["expectedBindingRevision"] = original["bindingRevision"]!.DeepClone();
                JsonObject reply;
                try
                {
                    reply = await api.SendAsync("device/managed-background-release", "revokedDeviceResponse",
                        body, "revokeDevice", DeviceBearer, token);
                }
                catch (NpepException error) when (error.Status is 401 or 404 or 409 or 426)
                {
                    throw new NpepException("MANAGED_BINDING_RELEASE_REQUIRED", error.Status);
                }
                if (reply.Text("deviceId") != original.Text("deviceId")) throw new NpepException("INVALID_RESPONSE");
                var revoked = UninstallBindingView(Required());
                revoked["state"] = "REVOKED";
                BeforeUninstallBindingChange?.Invoke(revoked);
                _vault.Clear(); _saved = null; _suspended = true; _session = null;
                return "REVOKED";
            }
            _suspended = true; _session = null;
            string outcome = "LOCAL_ONLY";
            if (_saved is not null)
            {
                if (_saved["pairingError"]?.GetValue<string>() is "BINDING_OCCUPIED" or "MANAGEMENT_SECRET_INVALID" or "REPLACEMENT_UNSUPPORTED" or "PAIRING_CANCELLED")
                {
                    _vault.Clear(); _saved = null;
                    return "CANCELLED";
                }
                // A crash during remote cleanup must not resume reporting on the next launch.
                var stopping = Required().Copy(); stopping["stage"] = "UNPAIRING"; Save(stopping);
                try
                {
                    using var api = Api();
                    // Confirmation might have committed even if its response was lost. Revoke that
                    // candidate device rather than assuming cancellation still applies to it.
                    if (_saved["confirm"] is JsonObject)
                    {
                        try
                        {
                            var recovered = await api.SendAsync("device/me", "registrationResponse", bearer: DeviceBearer, token: token);
                            CheckRegistration(recovered);
                            var recoveredState = Required().Copy(); recoveredState["registration"] = recovered;
                            Save(recoveredState);
                        }
                        catch (NpepException e) when (e.Status == 401) { }
                    }
                    if (_saved["registration"] is JsonObject registered)
                    {
                        var body = NpepProtocol.Body(); body["expectedBindingRevision"] = registered["bindingRevision"]!.DeepClone();
                        var reply = await api.SendAsync("device/revoke", "revokedDeviceResponse", body, "revokeDevice", DeviceBearer, token);
                        if (reply.Text("deviceId") != registered.Text("deviceId")) throw new NpepException("INVALID_RESPONSE");
                        var revoked = UninstallBindingView(Required());
                        revoked["state"] = "REVOKED";
                        BeforeUninstallBindingChange?.Invoke(revoked);
                        outcome = "REVOKED";
                    }
                    else if (_saved["pairing"] is JsonObject pairing)
                    {
                        await api.SendAsync("pairings/" + pairing.Text("pairingId") + "/cancel", "cancelledPairingResponse", NpepProtocol.Body(), "cancelPairing", PairBearer, token);
                        outcome = "CANCELLED";
                    }
                }
                catch (Exception error) when (error is NpepException or HttpRequestException or OperationCanceledException or IOException) { }
            }
            _vault.Clear(); _saved = null;
            return outcome;
        }
        finally { _gate.Release(); }
    }
    public void Dispose() { _vault.Dispose(); _gate.Dispose(); }
}
