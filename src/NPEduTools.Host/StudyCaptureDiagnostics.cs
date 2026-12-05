using System.Security.Cryptography;
using System.Text;
using NPEduTools.Contracts;

namespace NPEduTools.Host;

internal sealed record StudyCaptureEvent(DateTimeOffset ObservedUtc, Guid HostId, string ScopeHash, string Mode,
    SchoolNoiseWindow Window, string Kind, string Reason, Guid? SessionId, DateTimeOffset? SchoolTime, double? SampledSeconds);

internal sealed record StudyCaptureSample(Guid SessionId, double SampledSeconds);

// One observer per Host. Called by the report collector under its own lock.
// Only observed transitions and sample counts enter the local diagnostic journal.
internal sealed class StudyCaptureDiagnostics(Action<StudyCaptureEvent> record, Func<IReadOnlyList<StudyCaptureEvent>> recent,
    Func<StudyCaptureSample?> capture, TimeProvider? time = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SignalGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromMinutes(2);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Guid _hostId = Guid.NewGuid();
    private long? _polled;
    private string? _scope, _scopeHash;
    private WindowObservation? _current;
    private (string Mode, string Reason, long Observed)? _beforeWindow;

    private sealed class WindowObservation(SchoolNoiseWindow window, string mode, long now, TimeSpan remaining)
    {
        public SchoolNoiseWindow Window { get; } = window;
        public string Mode { get; } = mode;
        public long LastClock = now;
        public TimeSpan Remaining = remaining;
        public string? Condition;
        public Guid? SessionId;
        public double SampledSeconds;
        public long LastSample, LastCheckpoint;
        public bool HasSamples, Interrupted;
    }

    public void Observe(string? scope, bool selected, StudyHostState state)
    {
        long now = _time.GetTimestamp();
        if (!selected || scope != _scope || _current is { } existing && state.Mode != existing.Mode)
        {
            // Fence changes immediately, even between observations of sample progress.
            if (_current is { } previous)
                Write(previous, "ObservationEnded", "CONTEXT_CHANGED", null);
            _current = null;
            _beforeWindow = null;
            _polled = null;
            if (_scope != scope)
            {
                _scope = scope;
                _scopeHash = scope is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
            }
        }
        if (!selected || _scopeHash is null) return;

        var schoolNow = state.ClockReady ? state.SchoolNow : null;
        if (state is { Window: { } window, Phase: "Preparing" or "Active", PolicyState: "APPLIED" } &&
            schoolNow is { } clock && clock < window.End)
        {
            if (_current?.Window != window)
            {
                if (_current is { } previous) Write(previous, "ObservationEnded", "WINDOW_CHANGED", null);
                _current = new(window, state.Mode, now, window.End - clock);
                _polled = null;
                _current.Condition = Condition(state);
                Write(_current, "WindowObserved", _current.Condition, clock);
                if (_beforeWindow is { } priorCondition && priorCondition.Mode == state.Mode &&
                    _time.GetElapsedTime(priorCondition.Observed, now) <= SignalGrace)
                    Write(_current, "BeforeWindowIdentified", priorCondition.Reason, null);
                _beforeWindow = null;
            }
            _current.LastClock = now;
            _current.Remaining = window.End - clock;
        }
        if (_current is not { } current)
        {
            _beforeWindow = state.Phase == "Blocked" && IsWaitReason(state.Reason)
                ? (state.Mode, state.Reason, now) : null;
            return;
        }

        if (schoolNow >= current.Window.End || _time.GetElapsedTime(current.LastClock, now) >= current.Remaining)
        {
            Write(current, "ObservationEnded", schoolNow >= current.Window.End ? "WINDOW_ENDED" : "WINDOW_END_UNCONFIRMED", schoolNow);
            _current = null;
            return;
        }
        if (state.Phase == "Disabled" || state.Phase == "Blocked" && !IsWaitReason(state.Reason))
        {
            Write(current, "ObservationEnded", Condition(state), schoolNow);
            _current = null;
            return;
        }
        if (_polled is { } last && _time.GetElapsedTime(last, now) < PollInterval) return;
        if (_polled is { } prior && _time.GetElapsedTime(prior, now) >= SignalGrace && current.HasSamples && !current.Interrupted)
            Write(current, "ObserverDelayed", "OBSERVER_DELAYED", schoolNow);
        _polled = now;

        string condition = Condition(state);
        if (current.Condition != condition)
        {
            current.Condition = condition;
            Write(current, "ConditionChanged", condition, schoolNow);
        }
        var sample = capture();
        bool matches = sample is not null &&
            (state.Phase == "Active" && state.Window == current.Window &&
                 state.Execution is { Owner: "Schedule", SessionId: var session } && session == sample.SessionId ||
             current.SessionId == sample.SessionId && state.Phase == "Blocked" && IsWaitReason(state.Reason));
        if (matches && sample is { } actual && double.IsFinite(actual.SampledSeconds) && actual.SampledSeconds > 0 &&
            (actual.SessionId != current.SessionId || actual.SampledSeconds > current.SampledSeconds))
        {
            bool changedSession = actual.SessionId != current.SessionId;
            current.SessionId = actual.SessionId;
            current.SampledSeconds = actual.SampledSeconds;
            current.LastSample = now;
            if (!current.HasSamples || changedSession || current.Interrupted)
            {
                Write(current, current.HasSamples ? "SamplingResumed" : "FirstSamples", condition, schoolNow);
                current.Interrupted = false;
                current.HasSamples = true;
                current.LastCheckpoint = now;
            }
            else if (_time.GetElapsedTime(current.LastCheckpoint, now) >= CheckpointInterval)
            {
                Write(current, "SamplingCheckpoint", condition, schoolNow);
                current.LastCheckpoint = now;
            }
        }
        else if (current.HasSamples && !current.Interrupted && _time.GetElapsedTime(current.LastSample, now) >= SignalGrace)
        {
            current.Interrupted = true;
            Write(current, "SamplingInterrupted", condition == "WINDOW_ACTIVE" ? "NO_NEW_SAMPLES" : condition, schoolNow);
        }
    }

    public IEnumerable<string> Describe(string? scope, string mode, SchoolNoiseWindow window)
    {
        if (scope is null || scope != _scope || _scopeHash is null) yield break;
        var events = recent().Where(e => e.ScopeHash == _scopeHash && e.Mode == mode && e.Window == window).ToArray();
        var own = events.Where(e => e.HostId == _hostId).ToArray();
        var first = own.FirstOrDefault(e => e.Kind == "FirstSamples");
        if (first is not null)
            yield return $"本次后台首次确认有效采样{TimeText(first)}。";
        if (events.Any(e => e.HostId != _hostId && e.Kind is "FirstSamples" or "SamplingResumed" or "SamplingCheckpoint"))
            yield return "本时段更早的后台实例也曾取得有效采样。";

        int interruptionIndex = Array.FindLastIndex(own, e => e.Kind == "SamplingInterrupted");
        if (interruptionIndex >= 0)
        {
            var interruption = own[interruptionIndex];
            var resumed = own.Skip(interruptionIndex + 1).FirstOrDefault(e => e.Kind == "SamplingResumed");
            string status = $"观察到采样中断{TimeText(interruption)}，{ReasonText(interruption.Reason) ?? "有效样本未增加，原因待确认"}。";
            yield return resumed is null ? status : status + $"恢复采样{TimeText(resumed)}。";
        }
        else if (first is not null)
        {
            var wait = own.TakeWhile(e => e != first).LastOrDefault(e =>
                e.Kind is "WindowObserved" or "ConditionChanged" or "BeforeWindowIdentified" &&
                ReasonText(e.Reason) is not null);
            if (wait is not null)
                yield return wait.Kind == "BeforeWindowIdentified" ? $"识别到本时段前，观察到{ReasonText(wait.Reason)}。" :
                    $"首次采样前曾观察到{TimeText(wait)}，{ReasonText(wait.Reason)}。";
        }
    }

    private void Write(WindowObservation current, string kind, string reason, DateTimeOffset? schoolTime) =>
        record(new(_time.GetUtcNow(), _hostId, _scopeHash!, current.Mode, current.Window, kind, reason, current.SessionId,
            schoolTime, current.SessionId is null ? null : current.SampledSeconds));

    private static string Condition(StudyHostState state)
    {
        string reason = state.Phase == "Active" && state.Reason != "OFFLINE_CONTINUING"
            ? state.Execution?.Reason ?? state.Reason : state.Reason;
        return reason switch
        {
            "WINDOW_ACTIVE" or "PREPARING" or "OFFLINE_CONTINUING" or "SCHOOL_CLOCK_UNAVAILABLE" or "CAPTURE_STARTING" or
            "CAPTURE_BUSY" or "MICROPHONE_NOT_CONFIGURED" or "MICROPHONE_DISCONNECTED" or "WINDOW_FAILED" or "WINDOW_SKIPPED" or
            "EXAM_PAUSED" or "POLICY_EXPIRED" or "NOT_ELIGIBLE" or "CONFIGURATION_STALE" or "STUDY_OFFLINE" or "RATE_LIMITED" or
            "TEMPORARILY_UNAVAILABLE" or "MANUAL_ACTIVE" or "STATISTICS_STORE_UNAVAILABLE" or "SCHEDULE_STORE_UNAVAILABLE" or
            "OUTSIDE_WINDOW" or "AUTH_INVALID" or "BINDING_CHANGED" or "DISABLED" => reason,
            _ => "UNKNOWN"
        };
    }

    private static string TimeText(StudyCaptureEvent item) => item.SchoolTime is { } t ? $"（{t:HH:mm:ss}）" :
        $"（学校时间待确认，本机记录 {item.ObservedUtc:HH:mm:ss} UTC）";

    private static bool IsWaitReason(string reason) => reason is "SCHOOL_CLOCK_UNAVAILABLE" or "CONFIGURATION_STALE" or
        "STUDY_OFFLINE" or "RATE_LIMITED" or "TEMPORARILY_UNAVAILABLE";

    private static string? ReasonText(string reason) => reason switch
    {
        "SCHOOL_CLOCK_UNAVAILABLE" => "学校时间未确认",
        "MICROPHONE_DISCONNECTED" => "麦克风连接中断",
        "MICROPHONE_NOT_CONFIGURED" => "麦克风未配置",
        "CONFIGURATION_STALE" or "POLICY_EXPIRED" => "学校配置或采集许可待确认",
        "STUDY_OFFLINE" or "TEMPORARILY_UNAVAILABLE" => "学校服务暂不可用",
        "RATE_LIMITED" => "学校服务暂时限制请求",
        "SCHEDULE_STORE_UNAVAILABLE" or "STATISTICS_STORE_UNAVAILABLE" => "本机排程或统计文件不可用",
        "WINDOW_FAILED" => "采集异常",
        "WINDOW_SKIPPED" => "排程记录为本场停止",
        _ => null
    };
}
