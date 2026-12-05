using System.Security.Cryptography;
using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.Host;

/// <summary>Local offline maintenance credential; distinct from the school PIN. Caller holds capture lock.</summary>
public sealed partial class NoiseManagementStore
{
    private readonly string _path;
    private readonly string _schoolPathPrefix;
    private readonly TimeProvider _time;
    private Credential? _credential;
    private string? _error;
    private int _failures;
    private long? _lockedAt;
    private readonly Dictionary<Guid, Ticket> _tickets = [];
    private sealed record Credential(int Version, string Salt, string Hash);
    private sealed record Ticket(Guid InstanceId, Guid? SessionId, string Purpose, Guid RequestId, long IssuedAt,
        string? ClassroomPolicyVersion, bool RequiresUsb, long? NoiseRevision, bool RequiresClassroomPassword,
        ManualStudyCommand? ManualStudyTarget, RecorderCommand? RecordingTarget, StudyBanjianOpen? StudyBanjianTarget);
    private const int Iterations = 210000;
    public NoiseManagementStore(string directory, TimeProvider? time = null)
        : this(directory, time, null, false, null) { }

    internal NoiseManagementStore(string directory, TimeProvider? time, string? schoolPolicyDirectory, bool requireVerifiedPolicy,
        Func<string, bool>? canUseSchoolScope)
    {
        _path = Path.Combine(directory, "noise-management.json"); _time = time ?? TimeProvider.System;
        _schoolPathPrefix = schoolPolicyDirectory is null ? _path : Path.Combine(schoolPolicyDirectory, "noise-management.json");
        try
        {
            if (!File.Exists(_path)) return;
            if (new FileInfo(_path).Length > 2048) throw new InvalidDataException();
            _credential = JsonSerializer.Deserialize<Credential>(File.ReadAllText(_path));
            if (_credential is not { Version: 1 } || string.IsNullOrWhiteSpace(_credential.Salt) ||
                string.IsNullOrWhiteSpace(_credential.Hash) || Convert.FromBase64String(_credential.Salt).Length != 16 ||
                Convert.FromBase64String(_credential.Hash).Length != 32) throw new InvalidDataException();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException)
        { _error = "MANAGEMENT_STORE_UNAVAILABLE"; }
        finally { LoadSchool(requireVerifiedPolicy, canUseSchoolScope); ReadClassroomPasswordAvailability(); }
    }
    public bool Configured => _credential is not null && _error is null &&
        (_schoolScope is null || !_schoolPasswordWithdrawn);
    public string? Error => _error;
    public string? Configure(string? oldSecret, string newSecret, bool protectedSession)
    {
        if (_schoolScope is not null) return "SCHOOL_MANAGEMENT_REQUIRED";
        if (_error is not null) return _error;
        if (!NoiseManagementContract.SecretValid(newSecret)) return "INVALID_MANAGEMENT_SECRET";
        // Initial provisioning is not an escape hatch once a scheduled session has started.
        if (_credential is null && protectedSession) return "MANAGEMENT_NOT_CONFIGURED";
        if (_credential is not null && Verify(oldSecret) is { } denied) return denied;
        var salt = RandomNumberGenerator.GetBytes(16);
        var c = new Credential(1, Convert.ToBase64String(salt), Convert.ToBase64String(Derive(newSecret, salt)));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var file = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { JsonSerializer.Serialize(file, c); file.Flush(true); }
            File.Move(_path + ".tmp", _path, true); _credential = c; _tickets.Clear();
            return File.Exists(SchoolPath) ? SaveSchool() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _error = "MANAGEMENT_STORE_UNAVAILABLE"; return _error; }
    }
    private static byte[] Derive(string secret, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(secret, salt, Iterations, HashAlgorithmName.SHA256, 32);
    private string? Verify(string? secret)
    {
        if (_error is not null) return _error;
        if (_credential is not { } credential || (_schoolScope is not null && _schoolPasswordWithdrawn))
            return "MANAGEMENT_NOT_CONFIGURED";
        if (_lockedAt is { } since && _time.GetElapsedTime(since).TotalSeconds < 60) return "MANAGEMENT_RATE_LIMITED";
        if (_lockedAt is not null) { _lockedAt = null; _failures = 0; }
        if (!NoiseManagementContract.SecretValid(secret) || !CryptographicOperations.FixedTimeEquals(
            Derive(secret!, Convert.FromBase64String(credential.Salt)), Convert.FromBase64String(credential.Hash)))
        {
            if (++_failures >= 5) _lockedAt = _time.GetTimestamp();
            return "MANAGEMENT_SECRET_INVALID";
        }
        _failures = 0; return null;
    }
    internal string? VerifyCalibration(string? secret) => Verify(secret);
    internal void InvalidateTickets() => _tickets.Clear();
    public (Guid? Ticket, string? Error) Issue(NoiseManagementCommand c, Guid instance, Guid session)
    {
        if (c.InstanceId != instance || c.SessionId != session) return (null, "NoiseStateChanged");
        if (Verify(c.Secret) is { } error) return (null, error);
        return IssueAfterVerification(instance, session, c.Purpose!, c.TargetRequestId!.Value, null, false);
    }
    internal (Guid? Ticket, string? Error) IssueAfterVerification(Guid instance, Guid? session, string purpose,
        Guid requestId, string? policyVersion, bool requiresUsb, long? noiseRevision = null, bool requiresClassroomPassword = false,
        ManualStudyCommand? manualStudyTarget = null, RecorderCommand? recordingTarget = null, StudyBanjianOpen? studyBanjianTarget = null)
    {
        foreach (var id in _tickets.Where(p => _time.GetElapsedTime(p.Value.IssuedAt).TotalSeconds >= 60).Select(p => p.Key).ToArray()) _tickets.Remove(id);
        if (_tickets.Count >= 32) return (null, "MANAGEMENT_RATE_LIMITED");
        Guid ticket = Guid.NewGuid();
        _tickets[ticket] = new(instance, session, purpose, requestId, _time.GetTimestamp(), policyVersion, requiresUsb,
            noiseRevision, requiresClassroomPassword, manualStudyTarget, recordingTarget, studyBanjianTarget);
        return (ticket, null);
    }
    internal bool RequiresUsb(Guid? ticket, Guid requestId, string policyVersion) =>
        ticket is { } id && _tickets.TryGetValue(id, out var t) && t.RequiresUsb &&
        t.RequestId == requestId && t.ClassroomPolicyVersion == policyVersion && _time.GetElapsedTime(t.IssuedAt).TotalSeconds < 60;

    internal bool RequiresClassroomPassword(Guid? ticket) =>
        ticket is { } id && _tickets.TryGetValue(id, out var grant) && grant.RequiresClassroomPassword;

    public bool Consume(Guid? ticket, Guid instance, Guid session, string purpose, Guid requestId) =>
        CheckTicket(ticket, instance, session, purpose, requestId, null, null, consume: true);

    internal bool CheckTicket(Guid? ticket, Guid instance, Guid? session, string purpose, Guid requestId,
        string? policyVersion, long? noiseRevision, bool consume, ManualStudyCommand? manualStudyTarget = null,
        RecorderCommand? recordingTarget = null, StudyBanjianOpen? studyBanjianTarget = null)
    {
        if (ticket is null || !_tickets.TryGetValue(ticket.Value, out var t) ||
            t.InstanceId != instance || t.SessionId != session || t.Purpose != purpose || t.RequestId != requestId ||
            t.ClassroomPolicyVersion != policyVersion || t.NoiseRevision != noiseRevision || t.ManualStudyTarget != manualStudyTarget ||
            t.RecordingTarget != recordingTarget || t.StudyBanjianTarget != studyBanjianTarget ||
            _time.GetElapsedTime(t.IssuedAt).TotalSeconds >= 60) return false;
        if (consume) _tickets.Remove(ticket.Value);
        return true;
    }
}
