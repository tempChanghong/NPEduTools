using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Host;

internal sealed record ClassroomUsbKey(string KeyId, string MediaHash, string SecretHash);

// The device receipt identifies the effective policy that this Host actually installed.
// The school-wide sequence can change even when this particular classroom's rules do not.
internal sealed record ClassroomPolicy(long Revision, string PolicyId, string Source, string Stop, string Exit,
    IReadOnlyList<ClassroomUsbKey> Keys, int SchemaVersion, string? SwitchMode, string? StartManualStudy = null,
    string? StartManualRecording = null, string? OpenStudyBanjian = null)
{
    internal static bool IsDigest(string? text) =>
        text is { Length: 64 } && text.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static ClassroomPolicy Parse(JsonNode? node)
    {
        if (node is not JsonObject p || p.Count != 6 || p["schemaVersion"]?.GetValue<int>() is not (1 or 2 or 3 or 4 or 5 or 7) ||
            p["revision"]?.GetValue<long>() is not { } rev || rev < 0 || rev > NpepProtocol.MaxInteger ||
            p["policyId"]?.GetValue<string>() is not { } id || !IsDigest(id) || !p.ContainsKey("actions") ||
            p["source"]?.GetValue<string>() is not ("LEGACY" or "GRADE" or "CLASS") ||
            p["usbKeys"] is not JsonArray keys || keys.Count > 64)
            throw new InvalidDataException("Invalid classroom policy.");
        string source = p["source"]!.GetValue<string>();
        int schema = p["schemaVersion"]!.GetValue<int>();
        if (source == "LEGACY")
        {
            bool defaults = schema < 3 ? p["actions"] is null :
                p["actions"] is JsonObject a && ValidActionKeys(a, schema) && a.All(pair => pair.Value is null);
            if (!defaults || keys.Count != 0) throw new InvalidDataException("Invalid default policy.");
            return new(rev, id, source, "default", "default", [], schema, null);
        }
        if (p["actions"] is not JsonObject actions || !ValidActionKeys(actions, schema))
            throw new InvalidDataException("Invalid classroom actions.");
        var parsed = new List<ClassroomUsbKey>(keys.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nodeKey in keys)
        {
            if (nodeKey is not JsonObject key || key.Count != 3 ||
                key["keyId"]?.GetValue<string>() is not { } keyId || !Guid.TryParseExact(keyId, "D", out var guid) ||
                guid == Guid.Empty || guid.ToString("D") != keyId || !ids.Add(keyId) ||
                key["mediaHash"]?.GetValue<string>() is not { } media || !IsDigest(media) ||
                key["secretHash"]?.GetValue<string>() is not { } secret || !IsDigest(secret))
                throw new InvalidDataException("Invalid classroom key.");
            parsed.Add(new(keyId, media, secret));
        }
        string EffectiveRule(string action) => schema >= 3 && actions[action] is null ? "default" : ReadRule(actions[action]);
        string? banjianRule = actions["openStudyBanjian"] is { } board ? ReadRule(board) : null;
        if (banjianRule is not (null or "allow" or "deny" or "password"))
            throw new InvalidDataException("Invalid Banjian classroom action.");
        return new(rev, id, source, EffectiveRule("stopScheduledMonitoring"), EffectiveRule("exitBackground"),
            parsed.OrderBy(k => k.KeyId, StringComparer.Ordinal).ToArray(), schema,
            actions["switchClassroomMode"] is { } switchMode ? ReadRule(switchMode) : null,
            actions["startManualStudy"] is { } study ? ReadRule(study) : null,
            actions["startManualRecording"] is { } recording ? ReadRule(recording) : null, banjianRule);
    }

    private static bool ValidActionKeys(JsonObject actions, int schema)
    {
        // Device schema 7 adds Banjian to the five existing device actions.
        // Managed uninstall (Console schema 6) has its own device capability.
        int count = schema == 7 ? 6 : schema >= 3 ? schema : schema == 2 && actions.ContainsKey("switchClassroomMode") ? 3 : 2;
        return actions.Count == count && actions.ContainsKey("stopScheduledMonitoring") && actions.ContainsKey("exitBackground") &&
            (schema < 3 || actions.ContainsKey("switchClassroomMode")) && (schema < 4 || actions.ContainsKey("startManualStudy")) &&
            (schema < 5 || actions.ContainsKey("startManualRecording")) && (schema < 7 || actions.ContainsKey("openStudyBanjian"));
    }

    private static string ReadRule(JsonNode? node)
    {
        if (node is not JsonObject rule || rule.Count != 2 || !rule.ContainsKey("factor"))
            throw new InvalidDataException("Invalid action rule.");
        return (rule["mode"]?.GetValue<string>(), rule["factor"]?.GetValue<string>()) switch
        {
            ("ALLOW", null) => "allow", ("DENY", null) => "deny",
            ("VERIFY", "CLASS_PASSWORD") => "password", ("VERIFY", "USB") => "usb",
            ("VERIFY", "ANY") => "either", ("VERIFY", "ALL") => "both",
            _ => throw new InvalidDataException("Invalid action rule.")
        };
    }

    private bool SameBaseRules(ClassroomPolicy other) =>
        Source == other.Source && Stop == other.Stop && Exit == other.Exit && Keys.SequenceEqual(other.Keys);

    internal static bool UsesUsb(string? rule) => rule is "usb" or "both" or "either";

    internal bool CanFollow(ClassroomPolicy prior)
    {
        if (Revision < prior.Revision || SchemaVersion == 1 && prior.SwitchMode is not null) return false;
        if (PolicyId == prior.PolicyId) return SameBaseRules(prior) && SwitchMode == prior.SwitchMode &&
            StartManualStudy == prior.StartManualStudy && StartManualRecording == prior.StartManualRecording &&
            OpenStudyBanjian == prior.OpenStudyBanjian;
        if (Revision > prior.Revision) return true;
        if (SchemaVersion <= prior.SchemaVersion) return false;
        // Only actions omitted by the previous wire format can reveal a more specific scope or USB pool.
        bool revealsStudy = prior.SchemaVersion < 4 && StartManualStudy is not null;
        bool revealsRecording = prior.SchemaVersion < 5 && StartManualRecording is not null;
        bool revealsBanjian = SchemaVersion == 7 && (OpenStudyBanjian is not null || Source != "LEGACY");
        bool revealsClass = (revealsStudy || revealsRecording || revealsBanjian) && Source == "CLASS" &&
            prior.Source is "GRADE" or "LEGACY";
        bool revealsGrade = revealsBanjian && Source == "GRADE" && prior.Source == "LEGACY";
        if (Source != prior.Source && !revealsClass && !revealsGrade) return false;
        bool oldPoolNeeded = UsesUsb(Stop) || UsesUsb(Exit) || UsesUsb(SwitchMode) ||
            prior.SchemaVersion >= 4 && UsesUsb(StartManualStudy) || prior.SchemaVersion >= 5 && UsesUsb(StartManualRecording);
        bool revealsUsb = revealsStudy && UsesUsb(StartManualStudy) || revealsRecording && UsesUsb(StartManualRecording);
        if (!Keys.SequenceEqual(prior.Keys) && !(revealsUsb && !oldPoolNeeded && prior.Keys.Count == 0)) return false;
        // Match exactly the old wire projection of this revision before replacing it.
        string Project(string rule) => rule == "default" && prior.SchemaVersion < 3 && prior.Source != "LEGACY" ? "deny" : rule;
        return Project(Stop) == prior.Stop && Project(Exit) == prior.Exit &&
            (prior.SchemaVersion == 1 && prior.Source != "LEGACY" || SwitchMode == prior.SwitchMode) &&
            (prior.SchemaVersion < 4 || StartManualStudy == prior.StartManualStudy) &&
            (prior.SchemaVersion < 5 || StartManualRecording == prior.StartManualRecording) &&
            (Stop != prior.Stop || Exit != prior.Exit || SwitchMode != prior.SwitchMode || revealsStudy || revealsRecording || revealsBanjian);
    }
}

internal sealed class ClassroomPolicyStore
{
    private sealed record Saved(int SchemaVersion, string? Scope, JsonObject? Policy, bool Hold, bool Released = false);
    private readonly string _path;
    private readonly NoiseService _noise;
    private readonly Func<string, bool>? _canUseSchoolScope;
    private readonly bool _enforceManagedBackground;
    private bool _managedBackground;

    internal bool ManagedBackground => _managedBackground;
    internal string? Scope => _scope;
    private readonly ClassroomUsbPresence _usb = new();
    private string? _scope;
    private ClassroomPolicy? _current;
    private ClassroomPolicy? _awaitingSave;
    private bool _hold, _advertised, _dirty;
    private string? _error;

    internal ClassroomPolicyStore(string directory, NoiseService noise, bool requireVerifiedPolicy = false,
        Func<string, bool>? canUseSchoolScope = null, bool enforceManagedBackground = false, bool knownManagedBackground = false)
    {
        _noise = noise;
        _canUseSchoolScope = canUseSchoolScope;
        _enforceManagedBackground = enforceManagedBackground;
        _managedBackground = enforceManagedBackground && knownManagedBackground;
        _path = Path.Combine(directory, "classroom-action-policy.json");
        try
        {
            using var input = File.OpenRead(_path);
            if (input.Length > 131072) throw new InvalidDataException();
            var state = JsonSerializer.Deserialize<Saved>(input);
            if (state is not { SchemaVersion: 1 } || state.Scope is { Length: > 4096 or 0 } ||
                (state.Released
                    ? !enforceManagedBackground || knownManagedBackground || state.Hold || state.Scope is not null || state.Policy is not null
                    : state.Policy is null ? !state.Hold : state.Hold || state.Scope is null) ||
                state.Scope is { } scope && _canUseSchoolScope?.Invoke(scope) == false)
                throw new InvalidDataException();
            _scope = state.Scope;
            _managedBackground |= _enforceManagedBackground && _scope is not null;
            _current = state.Policy is null ? null : ClassroomPolicy.Parse(state.Policy);
            _hold = state.Hold;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (requireVerifiedPolicy || _managedBackground)
            {
                _error = "CLASSROOM_POLICY_AWAITING_VERIFICATION";
                _hold = true;
            }
        }
        catch (Exception e) when (StorageOrDataError(e))
        {
            _error = "CLASSROOM_POLICY_STORE_UNAVAILABLE";
            _hold = true;
        }
        Install();
    }

    internal void Bind(string? scope)
    {
        // A temporarily missing registration or an offline local detach cannot
        // release the school's exit boundary. Only a confirmed revocation can.
        if (scope is null && _managedBackground) return;
        if (scope is not null && _enforceManagedBackground) _managedBackground = true;
        if (_scope == scope && !_dirty) return;
        if (_scope != scope)
        {
            _hold |= _current is { Source: not "LEGACY" } || scope is not null && (_canUseSchoolScope is not null || _managedBackground);
            _current = null;
            _awaitingSave = null;
            _scope = scope;
            _advertised = false;
            _error = null;
            Install();
            _dirty = _hold;
        }
        if (_dirty)
        {
            try { Write(new(1, scope, null, true)); _dirty = false; }
            catch (Exception e) when (StorageOrDataError(e)) { _error = "CLASSROOM_POLICY_STORE_UNAVAILABLE"; }
        }
    }

    internal void Release(string scope)
    {
        if (_scope != scope && (_scope is not null || !_managedBackground)) return;
        if (!_enforceManagedBackground) { Bind(null); return; }
        try
        {
            // The installation's separate uninstall history can still require
            // verification. Record the authorized release of this action policy.
            Write(new(1, null, null, false, Released: true));
            _managedBackground = _hold = _dirty = _advertised = false;
            _scope = _error = null;
            _current = _awaitingSave = null;
            Install();
        }
        catch (Exception e) when (StorageOrDataError(e))
        {
            _hold = true;
            _error = "CLASSROOM_POLICY_STORE_UNAVAILABLE";
            Install();
        }
    }

    internal void Apply(string scope, JsonObject envelope)
    {
        if (_scope != scope) return;
        _advertised = envelope.ContainsKey("actionPolicy");
        if (!_advertised) return; // No assertion from an old KV. Retain the last applied policy.
        try
        {
            var raw = envelope["actionPolicy"] as JsonObject;
            var incoming = ClassroomPolicy.Parse(raw);
            // An older server cannot replace a rule it cannot express or read its receipt.
            var baseline = _awaitingSave ?? _current;
            if (incoming.SchemaVersion == 1 && baseline?.SwitchMode is not null ||
                incoming.SchemaVersion < 3 && baseline is { Source: not "LEGACY", SchemaVersion: >= 3 } priorV3 &&
                (priorV3.Stop == "default" || priorV3.Exit == "default") ||
                incoming.SchemaVersion < 4 && baseline?.StartManualStudy is not null ||
                incoming.SchemaVersion < 5 && baseline?.StartManualRecording is not null ||
                incoming.SchemaVersion < 7 && baseline is { SchemaVersion: 7 } priorV7 &&
                (priorV7.OpenStudyBanjian is not null || incoming.Revision <= priorV7.Revision && incoming.PolicyId != priorV7.PolicyId))
            {
                _advertised = false;
                return;
            }
            if (baseline is not null && !incoming.CanFollow(baseline))
                throw new InvalidDataException();
            if (_hold || _current?.Revision != incoming.Revision || _current.SchemaVersion != incoming.SchemaVersion)
            {
                _awaitingSave = incoming;
                Write(new(1, scope, raw, false));
            }
            bool changed = _hold || _current?.PolicyId != incoming.PolicyId;
            _current = incoming;
            _awaitingSave = null;
            _hold = _dirty = false;
            _error = null;
            if (changed) Install();
        }
        catch (Exception e) when (StorageOrDataError(e))
        {
            _error = e is IOException or UnauthorizedAccessException
                ? "CLASSROOM_POLICY_STORE_UNAVAILABLE" : "CLASSROOM_POLICY_INVALID";
            // Preserve a previously applied policy on malformed or stale input. With
            // no verified baseline, fail closed until a valid response is persisted.
            if (_current is null || _awaitingSave is { } waiting && _current.PolicyId != waiting.PolicyId)
            {
                // A known change may revoke a USB key or forbid exit. Fence the old
                // grant even when the normal policy file could not be promoted.
                _hold = true;
                Install();
                try { Write(new(1, scope, null, true)); _dirty = false; }
                catch (Exception writeError) when (StorageOrDataError(writeError)) { _dirty = true; }
            }
        }
    }

    internal JsonObject? Observe() => !_advertised ? null : new JsonObject
    {
        ["schemaVersion"] = _current?.SchemaVersion ?? 1, ["revision"] = _hold ? null : _current?.Revision,
        ["policyId"] = _hold ? null : _current?.PolicyId, ["error"] = _error
    };

    private void Install()
    {
        var policy = _current;
        string? manualRule = _hold ? "deny" : policy?.StartManualStudy;
        // An appointment belongs to this binding and action, independently of other published rules.
        var manualKeys = ClassroomPolicy.UsesUsb(manualRule) ? policy!.Keys : Array.Empty<ClassroomUsbKey>();
        var manualScope = new { scope = _scope, rule = manualRule ?? "default", keys = manualKeys };
        string manualVersion = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manualScope)));
        bool legacy = policy is null || policy.Source == "LEGACY";
        if (!_hold && legacy && !_managedBackground)
        {
            _noise.SetClassroomActionPolicy(null, null, null, null, credentialScope: _scope, manualStudyScopeVersion: manualVersion);
            return;
        }
        // Existing ALLOW rules remain visible in the administrator's policy editor
        // for review. They cannot authorize a normal exit on the managed runtime.
        bool exitReview = _managedBackground && (_hold || policy?.Exit == "allow");
        string exit = exitReview || _hold ? "deny" :
            _managedBackground && (legacy || policy!.Exit == "default") ? "password" : policy!.Exit;
        var id = _hold ? "awaiting-policy" : policy?.PolicyId ?? "legacy";
        var token = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_scope + "\n" + id)));
        _noise.SetClassroomActionPolicy(token, _hold ? "deny" : legacy ? "default" : policy!.Stop, exit,
            _hold || policy is null ? null : () => _usb.HasRegisteredKey(policy.Keys),
            _scope, _hold ? "deny" : policy?.SwitchMode, manualRule, manualVersion, _hold ? "deny" : policy?.StartManualRecording,
            _managedBackground, exitReview, policy?.Keys.Count > 0, _hold ? "deny" : policy?.OpenStudyBanjian);
    }

    private void Write(Saved next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using (var output = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(output, next);
            output.Flush(true);
        }
        File.Move(_path + ".tmp", _path, true);
    }

    private static bool StorageOrDataError(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or OverflowException;
}
