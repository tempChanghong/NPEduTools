using NPEduTools.Contracts;

namespace NPEduTools.Host;

public sealed partial class NoiseService
{
    private ClassroomActionPolicyState? _classroomPolicy;
    private string? _classroomCredentialScope;
    private string? _manualStudyScopeVersion;
    private long _manualStudyPolicyEpoch;
    private long _studyBanjianPolicyEpoch;
    private Func<bool>? _registeredUsbPresent;
    private bool _managedBackground, _managedBackgroundPolicyPending, _managedExitUsbReady;
    private sealed record UsbObservation(ClassroomActionPolicyState Policy, bool Present);

    internal void SetClassroomActionPolicy(string? version, string? stopMode, string? exitMode, Func<bool>? usbPresent,
        string? credentialScope = null, string? switchClassroomMode = null, string? startManualStudy = null,
        string? manualStudyScopeVersion = null, string? startManualRecording = null,
        bool managedBackground = false, bool managedBackgroundPolicyPending = false, bool managedExitUsbReady = false,
        string? openStudyBanjian = null)
    {
        lock (_sync)
        {
            var policy = version is null ? null : new ClassroomActionPolicyState(version, stopMode ?? "deny", exitMode ?? "deny",
                switchClassroomMode, startManualStudy, startManualRecording, openStudyBanjian);
            if (_manualStudyScopeVersion != manualStudyScopeVersion ||
                (_classroomPolicy?.StartManualStudy ?? "default") != (policy?.StartManualStudy ?? "default") ||
                (manualStudyScopeVersion is null && _classroomCredentialScope != credentialScope))
                _manualStudyPolicyEpoch++;
            if (StudyBanjianRule(_classroomPolicy) != StudyBanjianRule(policy) || _classroomCredentialScope != credentialScope)
                _studyBanjianPolicyEpoch++;
            _manualStudyScopeVersion = manualStudyScopeVersion;
            _registeredUsbPresent = usbPresent;
            _managedBackground = managedBackground;
            _managedBackgroundPolicyPending = managedBackgroundPolicyPending;
            _managedExitUsbReady = managedExitUsbReady;
            if (policy == _classroomPolicy && credentialScope == _classroomCredentialScope) return;
            _classroomPolicy = policy;
            _classroomCredentialScope = credentialScope;
            management?.InvalidateTickets();
            _exitReservation = null;
        }
    }

    internal NoiseProtectionState ClassroomProtection() => ClassroomProtection(1);

    private NoiseProtectionState ClassroomProtection(int version)
    {
        lock (_sync)
        {
            var status = Protection() with
            {
                ManagedBackground = _managedBackground,
                ManagedBackgroundPolicyPending = _managedBackground && (_managedBackgroundPolicyPending ||
                    (_classroomPolicy?.ExitHost switch
                    {
                        "password" => !ClassroomPasswordReady,
                        "usb" => !_managedExitUsbReady,
                        "either" => !ClassroomPasswordReady && !_managedExitUsbReady,
                        "both" => !ClassroomPasswordReady || !_managedExitUsbReady,
                        _ => false
                    }))
            };
            return _classroomPolicy is null ? status : status with
                { ClassroomPolicy = _classroomPolicy with {
                    SwitchClassroomMode = version >= 2 ? _classroomPolicy.SwitchClassroomMode : null,
                    StartManualStudy = version >= 4 ? _classroomPolicy.StartManualStudy : null,
                    StartManualRecording = version >= 5 ? _classroomPolicy.StartManualRecording : null,
                    OpenStudyBanjian = version >= 7 ? _classroomPolicy.OpenStudyBanjian : null }, Configured = ClassroomPasswordReady };
        }
    }

    private bool ClassroomPasswordReady => management is { ClassroomPasswordReady: true } &&
        (_classroomCredentialScope is null || management.MatchesSchool(_classroomCredentialScope));

    private string? ClassroomRule(string purpose) => purpose switch
    {
        "stop" when ScheduledLive => _classroomPolicy?.StopScheduled,
        "maintenance" => _classroomPolicy?.ExitHost,
        "switch-classroom-mode" => _classroomPolicy?.SwitchClassroomMode,
        "start-manual-study" => _classroomPolicy?.StartManualStudy,
        "start-manual-recording" => _classroomPolicy?.StartManualRecording,
        "open-study-banjian" => StudyBanjianRule(_classroomPolicy),
        _ => null
    };

    private static string StudyBanjianRule(ClassroomActionPolicyState? policy) => policy?.OpenStudyBanjian switch
    {
        null or "default" or "allow" => "allow",
        "password" => "password",
        _ => "deny"
    };

    internal sealed record StudyBanjianPermission(long PolicyEpoch, long? PasswordEpoch);

    internal (string? Error, StudyBanjianPermission? Permission) AuthorizeStudyBanjian(
        HostRequest request, StudyBanjianPermission? prior)
    {
        lock (_sync)
        {
            string rule = StudyBanjianRule(_classroomPolicy);
            if (rule == "deny") return ("CLASSROOM_ACTION_DENIED", null);
            if (prior is not null)
            {
                if (prior.PolicyEpoch != _studyBanjianPolicyEpoch ||
                    prior.PasswordEpoch is { } epoch && (!ClassroomPasswordReady || epoch != management?.ClassroomPasswordEpoch))
                    return ("CLASSROOM_POLICY_CHANGED", null);
                return (null, prior);
            }
            if (rule == "allow")
                return request.NoiseAuthorization is null
                    ? (null, new(_studyBanjianPolicyEpoch, null))
                    : ("CLASSROOM_POLICY_CHANGED", null);
            if (!ClassroomPasswordReady) return ("MANAGEMENT_NOT_CONFIGURED", null);
            if (CheckClassroomTicket(request, "open-study-banjian", rule, null) is { } error) return (error, null);
            return (null, new(_studyBanjianPolicyEpoch, management!.ClassroomPasswordEpoch));
        }
    }

    private static bool NeedsUsb(string rule, string? secret) =>
        rule is "usb" or "both" || rule == "either" && secret is null;

    // Opening a removable drive may stall. Only probe for a request with matching context,
    // outside the capture lock; validate its snapshot again in the action's critical section.
    private UsbObservation? ReadActionUsb(HostRequest request)
    {
        if (request.NoiseAuthorization is null && request.NoiseManagement is not { Action: "authorize", ClassroomPolicyVersion: not null })
            return null;
        ClassroomActionPolicyState policy;
        Func<bool> probe;
        lock (_sync)
        {
            if (_classroomPolicy is not { } current || _registeredUsbPresent is not { } read) return null;
            if (request.NoiseManagement is { Action: "authorize" } c)
            {
                if (c.ClassroomPolicyVersion != current.Version || c.InstanceId != _instance || c.SessionId != _session?.Id ||
                    ClassroomRule(c.Purpose!) is not { } rule || !NeedsUsb(rule, c.Secret)) return null;
            }
            else if (management?.RequiresUsb(request.NoiseAuthorization, request.RequestId, current.Version) != true)
                return null;
            policy = current;
            probe = read;
        }
        try { return new(policy, probe()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(policy, false); }
    }

    private bool UsbConfirmed(UsbObservation? usb) => usb is { Present: true } && ReferenceEquals(usb.Policy, _classroomPolicy);

    internal bool AuthorizeLocalUpgrade(HostRequest request, bool consume)
    {
        var usb = ReadActionUsb(request);
        lock (_sync)
        {
            if (ScheduledLive || _managedBackground && (_managedBackgroundPolicyPending || _classroomPolicy is null))
                return false;
            var rule = ClassroomRule("maintenance");
            return rule is null or "default" ? !_managedBackground && request.NoiseAuthorization is null
                : CheckClassroomTicket(request, "maintenance", rule, usb, consume) is null;
        }
    }

    private HostResponse IssueClassroomTicket(HostRequest request, NoiseManagementCommand c, string rule, UsbObservation? usb)
    {
        if (rule == "deny") return ManagementReply(request, "CLASSROOM_ACTION_DENIED");
        if (_classroomPolicy is null || c.ClassroomPolicyVersion != _classroomPolicy.Version)
            return ManagementReply(request, "CLASSROOM_POLICY_CHANGED");
        if (c.InstanceId != _instance || c.SessionId != _session?.Id)
            return ManagementReply(request, "NoiseStateChanged");
        if (management is null) return ManagementReply(request, "MANAGEMENT_UNSUPPORTED");
        if (c.Purpose == "start-manual-recording" && !SourcesAreFixed(c.RecordingTarget))
            return ManagementReply(request, "CLASSROOM_RECORDING_SOURCE_REQUIRED");
        if (c.Purpose == "open-study-banjian" && rule != "password")
            return ManagementReply(request, "CLASSROOM_POLICY_CHANGED");
        if (rule is not ("allow" or "usb" or "password" or "either" or "both"))
            return ManagementReply(request, "CLASSROOM_ACTION_DENIED");

        bool usbRequired = NeedsUsb(rule, c.Secret);
        bool passwordRequired = rule is "password" or "both" || rule == "either" && c.Secret is not null;
        if (usbRequired && !UsbConfirmed(usb)) return ManagementReply(request, "CLASSROOM_USB_REQUIRED");
        if (passwordRequired)
        {
            if (management.Source != "School") return ManagementReply(request, "SCHOOL_MANAGEMENT_REQUIRED");
            if (!ClassroomPasswordReady) return ManagementReply(request, "MANAGEMENT_NOT_CONFIGURED");
            if (c.Secret is null) return ManagementReply(request, "MANAGEMENT_REQUIRED");
            if (management.VerifyCalibration(c.Secret) is { } error) return ManagementReply(request, error);
        }
        var grant = management.IssueAfterVerification(_instance, _session?.Id, c.Purpose!, c.TargetRequestId!.Value,
            _classroomPolicy.Version, usbRequired, _revision, passwordRequired, c.ManualStudyTarget, c.RecordingTarget, c.StudyBanjianTarget);
        return ManagementReply(request, grant.Error, grant.Ticket);
    }

    private string? CheckClassroomTicket(HostRequest request, string purpose, string rule, UsbObservation? usb, bool consume = true)
    {
        if (rule == "deny") return "CLASSROOM_ACTION_DENIED";
        if (management is null || _classroomPolicy is null) return "MANAGEMENT_REQUIRED";
        string version = _classroomPolicy.Version;
        if (management.RequiresUsb(request.NoiseAuthorization, request.RequestId, version) && !UsbConfirmed(usb))
            return "CLASSROOM_USB_REQUIRED";
        return management.CheckTicket(request.NoiseAuthorization, _instance, _session?.Id, purpose, request.RequestId, version, _revision,
            consume: consume && request.Capability != "noise.management.prepare-exit", manualStudyTarget: request.ManualStudy,
            recordingTarget: request.Recording, studyBanjianTarget: request.StudyBanjian) ? null : "MANAGEMENT_REQUIRED";
    }

    private static bool SourcesAreFixed(RecorderCommand? command) => command?.Options is { } options &&
        (!options.Microphone || options.MicrophoneId != "default") && (!options.SystemAudio || options.SpeakerId != "default");

    internal string? AuthorizeManualRecordingStart(HostRequest request, bool consume)
    {
        var usb = ReadActionUsb(request);
        lock (_sync)
        {
            var rule = ClassroomRule("start-manual-recording");
            if (rule is null or "default") return request.NoiseAuthorization is null ? null : "CLASSROOM_POLICY_CHANGED";
            if (rule != "deny" && !SourcesAreFixed(request.Recording)) return "CLASSROOM_RECORDING_SOURCE_REQUIRED";
            return CheckClassroomTicket(request, "start-manual-recording", rule, usb, consume);
        }
    }
}
