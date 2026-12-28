using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

/// <summary>Presentation only. Host-owned desktop inactivity survives App restarts, but never resumes capture.</summary>
public sealed partial class StudyDisplayService(Func<(string? Scope, bool Selected, StudyHostState State)> sample, TimeProvider? time = null,
    Func<Guid?, StudyNoise?, (string Band, bool Qualified)>? thresholds = null, string? directory = null,
    Func<string?, string?, StudyNoise, StudyNoise>? calibratedThresholds = null, Action<Guid>? disciplineClaimed = null, Func<bool>? projection = null,
    Func<TimeSpan?>? inactivity = null)
{
    private readonly object _sync = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly StudyReminderStore _cooldown = new(directory, time);
    private readonly StudyStageReminderStore _stageReminders = new(directory);
    private Guid _instance = Guid.NewGuid();
    private string? _scope, _version;
    private string _mode = "Daily";
    private SchoolNoiseWindow? _lastWindow, _hiddenWindow;
    private SchoolNoiseWindow? _presentationWindow;
    private readonly StudyIdleReturn _hiddenReturn = new(time, inactivity);
    private bool _manualHidden;
    private bool _hiddenUntilStart;
    private Guid? _hiddenReservation;
    private readonly HashSet<Guid> _requests = [];
    private readonly Queue<Guid> _requestOrder = new();
    private static readonly TimeSpan BanjianLeaseDuration = TimeSpan.FromSeconds(6);
    private sealed record BanjianLease(StudyBanjianOpen Target, Guid Id, long Timestamp,
        NoiseService.StudyBanjianPermission? Permission, bool EditMode = false);
    private BanjianLease? _banjianLease;
    internal NoiseService? BanjianAccess { get; init; }

    internal void RevokeBanjianLease()
    {
        lock (_sync) _banjianLease = null;
    }

    private void ClearHide()
    {
        _hiddenWindow = null;
        _hiddenReservation = null;
        _manualHidden = false;
        _hiddenUntilStart = false;
        _hiddenReturn.Clear();
    }

    public void ResumeAfterExitWarning(StudyHostState expected)
    {
        lock (_sync)
        {
            var current = Snapshot();
            if (current is { PolicyState: "APPLIED", Phase: "Active", ClockReady: true } &&
                current.Version == expected.Version && current.Window == expected.Window)
                ClearHide();
        }
    }

    public StudyHostState Snapshot()
    {
        lock (_sync)
        {
            var current = sample(); var state = current.State;
            if (_scope != current.Scope || !current.Selected)
            {
                if (_scope != current.Scope) _instance = Guid.NewGuid();
                _scope = current.Scope; _lastWindow = null; ClearHide();
                _requests.Clear(); _requestOrder.Clear();
                ResetPresentations();
                _presentationWindow = null;
            }
            // A transport error has no version. Preserve only the display identity, never an active grant.
            bool waiting = StudyDisplayContinuation.TransientSchoolFailure(state) &&
                (state.Version is null || state.Version == _version);
            if ((!waiting && _version != state.Version) || _mode != state.Mode) {
                if (_hiddenUntilStart || _mode != state.Mode || state.Manual is not null) ClearHide();
                _mode = state.Mode; _lastWindow = null; _version = state.Version; _instance = Guid.NewGuid(); ResetPresentations();
            }
            // The end overlay is displayed only after observing this exact active window.
            // Reconnection, disabled policy, exam or invalid time cannot manufacture an end event.
            if (state.PolicyState != "APPLIED" || !state.ClockReady) _lastWindow = null;
            else if (state.Phase == "Active") _lastWindow = state.Window;
            if (state.PolicyState == "APPLIED" && state.ClockReady && state.Phase == "Outside" &&
                _lastWindow is { } ended && state.SchoolNow is { } now && now >= ended.End && now < ended.End.AddSeconds(5))
                state = state with { Phase = "Ended", Window = ended, Reason = "WINDOW_ENDED" };
            else if (state.Phase is not ("Active" or "Preparing" or "Ended")) _lastWindow = null;
            if (state.Window is { } presentationWindow && presentationWindow != _presentationWindow)
            {
                _presentationWindow = presentationWindow; _instance = Guid.NewGuid(); ResetPresentations();
            }
            // The actual start may differ from the reservation by a tick. Keep the
            // existing idle deadline only for this reservation, never for a new class.
            if (_hiddenReservation is { } reservation && state.Phase == "Active" &&
                state.Manual?.SessionId == reservation && state.Window is not null)
            {
                _hiddenWindow = state.Window;
                _hiddenReservation = null;
            }
            if (_hiddenUntilStart && !waiting && !StudyPresentationTiming.ScheduledPreparation(state))
                ClearHide();
            double hidden = HiddenSeconds(state);
            if (_hiddenWindow is not null && state.Window is not null && (state.Window != _hiddenWindow || hidden <= 0))
                ClearHide();
            bool projectionPriority = projection?.Invoke() == true;
            if (projectionPriority && current.Selected && _scope is not null && state.Window is { } mutedWindow && state.SchoolNow is { } mutedNow &&
                (state.Phase is "Preparing" or "Active" or "Ended" && StudyPresentationTiming.NoticeRemaining(state) > 0))
                _stageReminders.Claim(_scope + (_mode == "Exam" ? ":Exam" : ""), mutedWindow, state.Phase);
            return WithDisplay(state with { ProjectionPriority = projectionPriority }, current.Selected, hidden);
        }
    }

    private double HiddenSeconds(StudyHostState state) =>
        _hiddenWindow is not null && state.Window == _hiddenWindow ?
            _hiddenUntilStart ? (_hiddenWindow.Start - state.SchoolNow!.Value).TotalSeconds :
            _manualHidden ? 10801 : _hiddenReturn.Remaining : 0;

    // A command receipt must describe the exact window it checked. Sampling again
    // can cross the reservation start and substitute a different display instance.
    private StudyHostState WithDisplay(StudyHostState state, bool selected, double hidden)
    {
        bool available = !state.ProjectionPriority && selected && state.PolicyState == "APPLIED" && state.ClockReady &&
            state.Window is not null && state.Phase is "Preparing" or "Active" or "Ended" && hidden <= 0;
        if (!available || state.Phase != "Active" ||
            (_banjianLease is { EditMode: false } && BanjianHomeworkUnavailable(state))) _banjianLease = null;
        state = state with { Display = new(_instance, selected, available, hidden, _stageReminders.Error,
            hidden > 0 && !_manualHidden && !_hiddenUntilStart ? _hiddenReturn.Ready : null) };
        return state with { Threshold = ObserveThreshold(state) };
    }

    public HostResponse Handle(HostRequest request)
    {
        lock (_sync)
        {
            var state = Snapshot();
            if (request.Capability == "study.status") return new(1, request.RequestId, "Succeeded", null, "学校自习状态。", Study: state);
            if (request.Capability is "study.banjian" or "study.banjian.edit" or "manual.study.banjian" or "manual.study.banjian.edit")
                return AuthorizeBanjian(request, state);
            if (request.Capability == "study.presentation.epoch") return PresentationEpoch(request, state);
            if (request.Capability == "study.presentation") return ReceivePresentation(request, state);
            if (request.Capability == "study.reminder")
            {
                var reminder = request.StudyReminder;
                if (reminder?.Phase == "Discipline") return ClaimDiscipline(request, state);
                if (_scope is null || reminder is null || reminder.InstanceId != _instance || reminder.Version != state.Version || reminder.Window != state.Window ||
                    reminder.Phase != state.Phase || state.Display is not { Available: true } || state.SchoolNow is not { } now ||
                    state.Phase == "Preparing" && StudyPresentationTiming.NoticeRemaining(state) <= 0 ||
                    state.Phase == "Ended" && (now < reminder.Window.End || now >= reminder.Window.End.AddSeconds(5)) ||
                    state.Phase == "Active" && (now < reminder.Window.Start || now >= reminder.Window.Start.AddSeconds(5)))
                    return new(1, request.RequestId, "Rejected", "STUDY_STATE_CHANGED", "阶段已变化，不播放旧提示音。");
                var claimed = _stageReminders.Claim(_scope + (_mode == "Exam" ? ":Exam" : ""), reminder.Window, reminder.Phase);
                if (claimed == StudyStageClaim.Duplicate) return new(1, request.RequestId, "Suppressed", null, "本阶段已申请提示音，不重复播放。");
                if (claimed == StudyStageClaim.Unavailable)
                    return new(1, request.RequestId, "Rejected", _stageReminders.Error, "阶段提示音记录暂不可用；监测和展示继续。", Study: Snapshot());
                return new(1, request.RequestId, "Succeeded", null, "仅允许当前阶段一次提示音。");
            }
            var command = request.StudyHide;
            bool show = request.Capability == "study.show";
            if (request.Capability is not ("study.hide" or "study.show") || command is null || command.InstanceId != _instance || command.Version != state.Version ||
                command.Window != state.Window || state.PolicyState != "APPLIED" || !state.ClockReady ||
                state.ProjectionPriority || state.Display is not { Selected: true } ||
                command.UntilScheduledStart != (!show && StudyPresentationTiming.ScheduledPreparation(state)) ||
                (show ? state.Phase is not ("Preparing" or "Active") : !StudyPresentationTiming.CanHideDisplay(state)))
                return new(1, request.RequestId, "Rejected", "STUDY_STATE_CHANGED", "自习状态已变化，请重新查看。", Study: state);
            if (_requests.Contains(request.RequestId)) return new(1, request.RequestId, "Succeeded", null, "该展示请求已处理。", Study: state);
            _requests.Add(request.RequestId); _requestOrder.Enqueue(request.RequestId);
            if (_requestOrder.Count > 128) _requests.Remove(_requestOrder.Dequeue());
            if (show)
            {
                ClearHide();
                return new(1, request.RequestId, "Succeeded", null, state.Phase == "Preparing" ?
                    "已恢复自习展示，尚未开始采集。" : "已恢复当前自习展示，监测继续。", Study: WithDisplay(state, state.Display.Selected, 0));
            }
            if (state.Display.HiddenRemainingSeconds <= 0)
            {
                // Legacy school TemporaryHideSeconds is retained on the wire, but no longer limits
                // computer use to 1–3 elapsed minutes. Scheduled sessions use ten idle minutes.
                int seconds = state.Manual?.HideSeconds ?? StudyIdleReturn.DefaultSeconds;
                _manualHidden = state.Manual is { HideSeconds: null };
                _hiddenUntilStart = command.UntilScheduledStart;
                _hiddenWindow = state.Window;
                _hiddenReservation = state.Phase == "Preparing" ? state.Manual?.SessionId : null;
                if (!_manualHidden && !_hiddenUntilStart) _hiddenReturn.Start(seconds);
            }
            return new(1, request.RequestId, "Succeeded", null, _hiddenUntilStart ? "已收起，自习开始时自动返回。" : state.Phase == "Preparing" ?
                "已收起展示，预约仍保留。" : "临时收起展示，监测按原规则运行。",
                Study: WithDisplay(state, state.Display.Selected, HiddenSeconds(state)));
        }
    }

    private HostResponse AuthorizeBanjian(HostRequest request, StudyHostState state)
    {
        var command = request.StudyBanjian;
        var homework = state.Settings?.Homework.Enabled == true && state.Homework is { State: "READY" } ready
            ? ready.SnapshotId : null;
        bool editMode = request.Capability is "study.banjian.edit" or "manual.study.banjian.edit";
        bool manual = request.Capability is "manual.study.banjian" or "manual.study.banjian.edit";
        bool authorized = request.StudyBanjianLeased && _scope is not null && command is not null &&
            state is { PolicyState: "APPLIED", Phase: "Active", ClockReady: true, ProjectionPriority: false,
                Display: { Selected: true, Available: true }, SchoolNow: { } now } &&
            command.InstanceId == _instance && command.Version == state.Version && command.Window == state.Window &&
            now >= command.Window.Start && now < command.Window.End &&
            (manual ? state.Manual is { State: "Active", SessionId: { } session } && command.ManualSessionId == session
                    : state.Manual is null && command.ManualSessionId is null);
        if (!authorized || command is null) return BanjianDenied(request, "STUDY_BANJIAN_UNAVAILABLE");
        // Edit mode deliberately skips the homework readiness and snapshot checks: a
        // teacher may need to create the assignment before it is available on this PC.
        if (!editMode && BanjianHomeworkUnavailable(state)) return BanjianDenied(request, "STUDY_BANJIAN_HOMEWORK_UNAVAILABLE");
        if (!editMode && command.SnapshotId != homework) return BanjianDenied(request, "STUDY_BANJIAN_UNAVAILABLE");

        var lease = _banjianLease;
        if (request.StudyBanjianPermit is { } id &&
            (lease is null || lease.Id != id || lease.Target != command || lease.EditMode != editMode ||
             _time.GetElapsedTime(lease.Timestamp) >= BanjianLeaseDuration))
            return BanjianDenied(request, "CLASSROOM_POLICY_CHANGED");

        var permission = BanjianAccess?.AuthorizeStudyBanjian(request, request.StudyBanjianPermit is null ? null : lease?.Permission);
        if (permission?.Error is { } denied) return BanjianDenied(request, denied);
        if (BanjianAccess is null && request.NoiseAuthorization is not null) return BanjianDenied(request, "MANAGEMENT_REQUIRED");
        Guid permit = request.StudyBanjianPermit ?? Guid.NewGuid();
        _banjianLease = new(command, permit, _time.GetTimestamp(), permission?.Permission, editMode);
        return new(1, request.RequestId, "Succeeded", null,
            editMode ? "允许在自习中使用班笺编辑作业。" : "允许显示本场自习的只读班笺。", Study: state, StudyBanjianPermit: permit);
    }

    private static bool BanjianHomeworkUnavailable(StudyHostState state) =>
        state.Settings?.Homework.Enabled == true && state.Homework is not { State: "READY", SnapshotId: not null };

    private HostResponse BanjianDenied(HostRequest request, string error)
    {
        if (request.StudyBanjianPermit is { } id && _banjianLease?.Id == id) _banjianLease = null;
        string message = error switch
        {
            "CLASSROOM_ACTION_DENIED" => "学校安全策略禁止在自习中打开班笺。",
            "MANAGEMENT_REQUIRED" => "需要验证本班的学校管理口令。",
            "MANAGEMENT_NOT_CONFIGURED" => "本班的学校管理口令尚不可用，请联系学校管理员。",
            "STUDY_BANJIAN_UNAVAILABLE" => "自习或作业范围已变化，暂不能打开班笺。",
            "STUDY_BANJIAN_HOMEWORK_UNAVAILABLE" => "本场作业尚未同步，暂不能打开班笺。",
            _ => "自习班笺的授权已变化，请重新打开。"
        };
        return new(1, request.RequestId, "Rejected", error, message);
    }
}
