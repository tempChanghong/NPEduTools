using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

/// <summary>One owner for manual/automatic sessions. All mutations and start intents are serialized.</summary>
public sealed partial class RecordingService : IAsyncDisposable
{
    private static readonly long AutomaticLeaseTicks = Stopwatch.Frequency * 12L;
    private static readonly long AutomaticRecoveryTicks = Stopwatch.Frequency * 30L;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _leaseGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenSource _preflightLifetime = new();
    private readonly Func<SchoolClockFrame> _snapshot;
    private readonly Func<bool> _modePaused;
    private readonly Func<bool> _remoteExamPaused;
    private readonly RuntimeOperationGate _runtimeGate;
    private readonly NoiseService? _classroomActions;
    private int _runtimeReserved;
    private readonly SchoolClockTracker _clock = new();
    private readonly RecordingExecutionLedger _ledger;
    private readonly string _bookPath, _executable;
    private readonly string? _fixture;
    private readonly Task _loop;
    private RecorderProcess? _worker;
    private RecordingOptions? _options;
    private PlannedRecording? _activePlan;
    private Guid _activeProfile;
    private bool _enabled, _valid = true, _stopping;
    private Guid _client;
    private long _appLease;
    private long _enabledAt;
    private long _automaticRecoveryUntil;
    private long _recoveryLeaseSince;
    private long _pendingAutomaticLease;
    private long _nextRecoveryProbe;
    private Task<string?>? _recoveryProbe;
    private long _nextBusyRetryAt, _enableVersion;
    private int _enablePreparing;
    private bool _recoveryProbed, _leaseStopRequested, _automaticNeedsReview;
    private Guid _manualClient;
    private (Guid RequestId, RecorderCommand Command)? _acceptedManual;
    private long _manualLease;
    private sealed record UpcomingSnapshot(PlannedRecording? Plan, Guid Profile, string State)
    { public PlannedRecording[] Plans { get; init; } = []; }
    private UpcomingSnapshot _upcoming = new(null, Guid.Empty, "Pending");
    private string _message = "自动录制未启用", _error = "";
    private RecordingState _last = new("Idle", "准备录制");
    private static TimeSpan Elapsed => Stopwatch.GetElapsedTime(0);
    public RecordingService(string pipe, string directory, Func<SchoolClockFrame> snapshot, Func<bool>? modePaused = null,
        Func<bool>? remoteExamPaused = null, RuntimeOperationGate? runtimeGate = null, NoiseService? classroomActions = null)
        : this(RecordingSessionEvidence.Inspect, pipe, directory, snapshot, modePaused, remoteExamPaused, runtimeGate, classroomActions)
    { }

    internal RecordingService(Func<RecordingExecution, RecordingSessionFinding> inspect, string pipe, string directory, Func<SchoolClockFrame> snapshot,
        Func<bool>? modePaused = null, Func<bool>? remoteExamPaused = null, RuntimeOperationGate? runtimeGate = null, NoiseService? classroomActions = null,
        int[]? evidenceRetryDelays = null, TimeSpan? evidenceTailInterval = null)
    {
        _evidenceRetryDelays = evidenceRetryDelays ?? DefaultEvidenceRetryDelays;
        if (_evidenceRetryDelays.Any(delay => delay < 0))
            throw new ArgumentOutOfRangeException(nameof(evidenceRetryDelays), "证据重试延迟不能为负数。");
        _evidenceTailInterval = evidenceTailInterval ?? DefaultEvidenceTailInterval;
        if (_evidenceTailInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(evidenceTailInterval), "证据尾随探测间隔不能为负数。");
        _snapshot = snapshot;
        _modePaused = modePaused ?? (() => false);
        _remoteExamPaused = remoteExamPaused ?? (() => false);
        _runtimeGate = runtimeGate ?? new();
        _classroomActions = classroomActions;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pipe)))[..24];
        _bookPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NPEduTools", "ui", hash + ".recording-plans.json");
        _executable = Path.Combine(AppContext.BaseDirectory, "Recorder", "NPEduTools.Recorder.exe");
        _fixture = pipe.StartsWith("NPEduTools.Test.", StringComparison.Ordinal) ? Environment.GetEnvironmentVariable("NPEEDUTOOLS_RECORDING_FIXTURE") : null;
        _ledger = new(Path.Combine(directory, "recording-executions.json"));
        try { _ledger.Load(); } catch (Exception error) when (error is not OutOfMemoryException) { _valid = false; _error = error.Message; }
        _reconciliation = _valid ? ReconcileRecordingsAsync(inspect, _lifetime.Token) : Task.CompletedTask;
        _loop = RunAsync();
    }
    public RecordingState State => _worker?.State ?? _last;
    public AutomaticRecordingState Automatic
    {
        get
        {
            bool localPause = _modePaused(), remotePause = _remoteExamPaused();
            var upcoming = ReadUpcoming(localPause || remotePause);
            string message = upcoming.State == "ReviewRequired" ? _message :
                remotePause ? "远程考试状态已暂停自动录制；原计划保留。" :
                localPause ? "课堂模式已暂停自动录制；原计划保留。" : _message;
            var value = new AutomaticRecordingState(_enabled, _client,
                message, _ledger.Document.SkipDate,
                RecentExecutions(), string.IsNullOrEmpty(_error) ? null : _error, localPause || remotePause, upcoming.Next, upcoming.State);
            // Long Unicode paths/reasons must not make the entire status endpoint exceed its frame limit.
            while (value.Recent.Length > 0 && JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json).Length > 32000)
                value = value with { Recent = value.Recent[..^1] };
            return value;
        }
    }
    private (UpcomingRecording? Next, string State) ReadUpcoming(bool suspended)
    {
        if (!_enabled) return (null, _automaticNeedsReview ? "ReviewRequired" : "Disabled");
        if (suspended) return (null, "Suspended");
        var clock = _clock.Read(Elapsed);
        if (clock is { Fresh: true, Now: { } knownNow } &&
            _ledger.Document.SkipDate == DateOnly.FromDateTime(knownNow.Date)) return (null, "SkippedToday");
        if (_automaticRecoveryUntil != 0) return (null, "Recovering");
        if (Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease) || Volatile.Read(ref _runtimeReserved) != 0 || _runtimeGate.ExamRequested)
            return (null, "Pending");
        if (!clock.CanStart || clock.Now is not { } now) return (null, "ClockPending");
        var snapshot = _upcoming;
        if (snapshot.Plan is not { } next) return (null, snapshot.State);
        if (next.Start <= now.AddMilliseconds(clock.AgeMs) || _ledger.Contains(snapshot.Profile, next, snapshot.Plans)) return (null, "Pending");
        return (new(next.Lesson.Subject, next.Start, next.End, SkipTarget: UpcomingTarget(next, snapshot.Profile)), "Ready");
    }
    private string UpcomingTarget(PlannedRecording plan, Guid profile)
    {
        var target = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Profile = profile, Date = DateOnly.FromDateTime(plan.Lesson.Start.Date), plan.Key,
            plan.Lesson.Number, plan.Lesson.SubjectId, plan.Lesson.Subject,
            LessonStart = plan.Lesson.Start, LessonEnd = plan.Lesson.End, plan.Start, plan.End
        })));
        // A delayed retry of the original skip must not re-skip a restored lesson.
        var restored = _ledger.Document.RestoredSkips?.LastOrDefault(item =>
            item.Skipped.Date == DateOnly.FromDateTime(plan.Lesson.Start.Date) &&
            item.Skipped.Key == plan.Key && item.Skipped.SkipReceipt?.ProfileId == profile);
        return restored is null ? target : Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { target, restored.Skipped.SessionId })));
    }

    private PlannedRecording? SetUpcoming(PlannedRecording[] plans, DaySchedule? source, DateTimeOffset effectiveNow)
    {
        var profile = source?.ProfileId ?? Guid.Empty;
        var next = plans.FirstOrDefault(p => CanRecordPlan(p, source) && p.Start > effectiveNow && !_ledger.Contains(profile, p, plans));
        _upcoming = new(next, profile, next is null ? "None" : "Ready") { Plans = plans };
        return next;
    }
    private static bool CanRecordPlan(PlannedRecording plan, DaySchedule? source) =>
        plan.Selected && !plan.Conflict && (plan.Fixed || source is { Enabled: true, ClockVerified: true });
    private RecordingPlanBook ReadBook()
    {
        if (!File.Exists(_bookPath)) throw new InvalidDataException("请先在计划页保存录课规则。");
        return new RecordingPlanBookStore(_bookPath).Read();
    }
    public async Task<HostResponse> HandleAsync(HostRequest request)
    {
        if (request.Capability == "recording.status")
        {
            var reply = Reply(request);
            if (request.Automatic?.Action is not (RecordingContract.ReadRestoreOptions or RecordingContract.ReadPlanStatus))
                return reply;
            var status = WithRestoreOptions(reply.Automatic!);
            if (_valid && request.Automatic.Action == RecordingContract.ReadPlanStatus)
            {
                var clock = _clock.Read(Elapsed);
                var info = _ledger.Status(clock.CanStart && clock.Now is { } now && now.AddMilliseconds(clock.AgeMs).Date == now.Date
                    ? DateOnly.FromDateTime(now.Date) : null);
                status = status with { Ledger = info };
                if (JsonSerializer.SerializeToUtf8Bytes(reply with { Automatic = status }, Protocol.Json).Length > Protocol.MaxFrameBytes)
                {
                    status = status with { Ledger = info with { FixedPhases = [], Complete = false } };
                    if (JsonSerializer.SerializeToUtf8Bytes(reply with { Automatic = status }, Protocol.Json).Length > Protocol.MaxFrameBytes)
                        status = status with { Ledger = null };
                }
            }
            return reply with { Automatic = status };
        }
        if (request.Capability == "recording.automatic" && request.Automatic is { } automatic)
        {
            if (automatic.Action == "lease") return ReceiveLease(request, automatic.ClientId);
            if (automatic.Action is "enable" or RecordingContract.UpdateNextOptions)
                return await PrepareOptionsAsync(request, automatic);
            // Read-only evidence re-verification must not wait for the runtime mutation
            // gate or a long recording mutation; it only queues a wake-up for its volume.
            if (automatic.Action == "recheck") return RecheckEvidence(request, automatic);
        }
        using var reservation = _runtimeGate.TryEnterMutation();
        if (reservation is null) return RuntimeBusy(request);
        return await HandleCoreAsync(request);
    }

    private HostResponse ReceiveLease(HostRequest request, Guid client)
    {
        bool stopping;
        lock (_leaseGate)
        {
            stopping = _stopping;
            if (!stopping)
            {
                long now = Stopwatch.GetTimestamp();
                if (_enabled && _client == client) ReceiveAutomaticLease(now);
                if (_manualClient != Guid.Empty && _manualClient == client)
                    Volatile.Write(ref _manualLease, now + AutomaticLeaseTicks);
            }
        }
        return stopping
            ? new(Protocol.Version, request.RequestId, "Rejected", "RecordingOperationFailed", "后台正在停止。")
            : new(Protocol.Version, request.RequestId, "Succeeded", null, "续租已处理。");
    }

    private HostResponse RecheckEvidence(HostRequest request, AutomaticRecordingCommand command)
    {
        try
        {
            bool stopping, enabled;
            Guid client;
            lock (_leaseGate)
            {
                stopping = _stopping;
                enabled = _enabled;
                client = _client;
            }
            if (stopping) throw new InvalidOperationException("后台正在停止。");
            if (!_valid) throw new InvalidDataException(_error);
            if (enabled && command.ClientId != client)
                throw new InvalidOperationException("自动录制的管理会话已变化，请重新连接。");
            if (command.ClientId == Guid.Empty)
                return RecheckRejected(request, "RECORDING_RECHECK_CLIENT_REQUIRED", "请重新连接录制后台后再核对。");
            if (command.SessionId is not { } sessionId || sessionId == Guid.Empty)
                return RecheckRejected(request, "RECORDING_RECHECK_SESSION_REQUIRED", "请更新界面后重新核对录课记录。");
            // The ledger publishes immutable snapshots, so this read-only lookup must
            // not wait for a recording mutation that holds the serialization gate.
            var entry = _ledger.Document.Entries.TakeLast(RecentExecutionCount)
                .FirstOrDefault(item => item.SessionId == sessionId);
            if (entry is null)
                return RecheckRejected(request, "RECORDING_RECHECK_SESSION_NOT_FOUND", "这段录课已不在最近记录中，无法重新核对。");
            if (entry.Phase == "Recorded")
                return RecheckRejected(request, "RECORDING_RECHECK_ALREADY_RECORDED", "这段录课已确认保存，无需重新核对。");
            if (!CanCheckEvidence(entry.Phase))
                return RecheckRejected(request, "RECORDING_RECHECK_NOT_CHECKABLE", "这段录课当前不需要核对结果。");
            var directory = _ledger.RecoveryHint(entry);
            if (directory is null || EvidenceVolume(directory) is not { } volume)
                return RecheckRejected(request, "RECORDING_RECHECK_LOCATION_UNAVAILABLE", "这段录课没有可核对的保存位置。");
            RequestEvidenceRecheck(volume);
            return new(Protocol.Version, request.RequestId, "Succeeded", null,
                "已请求重新核对这段录课，后台将立即检查保存位置。", Recording: State, Automatic: Automatic);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return OperationFailed(request, error.Message); }
    }

    private HostResponse RecheckRejected(HostRequest request, string code, string message) =>
        new(Protocol.Version, request.RequestId, "Rejected", code, message, Recording: State, Automatic: Automatic);

    private async Task<HostResponse> PrepareOptionsAsync(HostRequest request, AutomaticRecordingCommand command)
    {
        if (Interlocked.CompareExchange(ref _enablePreparing, 1, 0) != 0)
            return OperationFailed(request, "正在检查录制设备与保存位置，请等待检查结束。");
        try
        {
            long version;
            using (var admission = _runtimeGate.TryEnterMutation())
            {
                if (admission is null) return RuntimeBusy(request);
                await _gate.WaitAsync();
                try
                {
                    if (command.Action == RecordingContract.UpdateNextOptions)
                    {
                        lock (_leaseGate) RequireNextOptions(command.ClientId);
                    }
                    else
                    {
                        RequireEnableOwner(command.ClientId);
                        _ = ReadBook();
                        _clock.ConfirmDate();
                        if (!_clock.Read(Elapsed).CanStart) throw new InvalidOperationException("请等待学校时间校验完成，核对日期后再启用。");
                    }
                    version = _enableVersion;
                }
                finally { _gate.Release(); }
            }

            // The child checks the output folder. No scheduling or runtime gate
            // is held while the device or the share responds.
            await PreflightAsync(command.Options!);
            using var reservation = _runtimeGate.TryEnterMutation();
            return reservation is null ? RuntimeBusy(request) : await HandleCoreAsync(request, version);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return OperationFailed(request, error.Message); }
        finally { Volatile.Write(ref _enablePreparing, 0); }
    }

    private void RequireEnableOwner(Guid client)
    {
        if (_stopping) throw new InvalidOperationException("后台正在停止。");
        if (!_valid) throw new InvalidDataException(_error);
        if (_enabled && _client != client) throw new InvalidOperationException("自动录制已由另一窗口管理。");
    }

    private async Task<HostResponse> HandleCoreAsync(HostRequest request, long? enableVersion = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (_stopping) throw new InvalidOperationException("后台正在停止。");
            if (request.Capability == "recording.command")
            {
                var command = request.Recording!;
                if (command.Action == "start")
                {
                    if (_acceptedManual is { } accepted && accepted.RequestId == request.RequestId)
                    {
                        if (accepted.Command != command)
                            return new(Protocol.Version, request.RequestId, "Rejected", "RECORDING_REQUEST_CONFLICT",
                                "该请求编号已经用于其他录课设置。请核对原录制状态。", Recording: State, Automatic: Automatic);
                        if (State.Control?.SessionId == request.RequestId) return Reply(request);
                        return new(Protocol.Version, request.RequestId, "Rejected", "RECORDING_SESSION_CHANGED",
                            "原录课申请已经受理，当前录制会话已变化。", Recording: State, Automatic: Automatic);
                    }
                    if (Volatile.Read(ref _runtimeReserved) != 0)
                        return new(Protocol.Version, request.RequestId, "Rejected", "RuntimeOperationBusy",
                            "正在切换运行环境，请等待操作结束后再开始录制。", Recording: State, Automatic: Automatic);
                    if (State.Active) throw new InvalidOperationException("已有录制会话，请先结束当前会话。");
                    if (!await RetireAsync()) throw new InvalidOperationException("上一录制仍在收尾，请稍后重试。");
                    RequireManualStart(request, consume: false);
                    var control = new RecorderControl("Manual", request.RequestId, "", 0, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
                    await StartAsync(command.Options!, control, () =>
                    {
                        RequireManualStart(request, consume: true);
                        // Record admission before sending anything to the worker. A lost response may still have started capture.
                        _acceptedManual = (request.RequestId, command);
                        lock (_leaseGate)
                        {
                            _manualClient = command.ClientId!.Value;
                            Volatile.Write(ref _manualLease, RecorderDeadline.After(TimeSpan.FromSeconds(12)));
                        }
                        return Task.CompletedTask;
                    });
                }
                else
                {
                    var expected = command.Control!;
                    if (_worker is null || !State.Active || State.Control?.Matches(expected) != true) throw new InvalidOperationException("会话已变化，旧操作不会影响新的录制。");
                    if (command.Action == "stop" && expected.Owner == "Automatic")
                        MarkAutomaticFinalizing(expected, "用户提前结束本节；不再重复开始。");
                    await _worker.CommandAsync(command.Action, expected);
                }
            }
            else
            {
                var command = request.Automatic!;
                if (_enabled && command.Action != "enable" && command.ClientId != _client)
                    throw new InvalidOperationException("自动录制的管理会话已变化，请重新连接。");
                // Check under the recorder gate, before changing either the day ledger or the master switch.
                if (command.Action is "disable" or "skip-day" && command.SessionId is { } reviewed)
                {
                    var active = State is { Active: true, Control.Owner: "Automatic" } live ? live.Control.SessionId : Guid.Empty;
                    if (active != reviewed)
                        return new(Protocol.Version, request.RequestId, "Rejected", "RecordingChanged",
                            "录课场次已变化，未执行操作。请重新核对。", Recording: State, Automatic: Automatic);
                }
                switch (command.Action)
                {
                    case "enable":
                        RequireEnableOwner(command.ClientId);
                        if (enableVersion != _enableVersion) throw new InvalidOperationException("录制状态在检查期间发生变化，请重新启用。");
                        _ = ReadBook();
                        _clock.Accept(_snapshot(), Elapsed, 0);
                        if (!_clock.Read(Elapsed).CanStart) throw new InvalidOperationException("请等待学校时间校验完成，核对日期后再启用。");
                        _error = "";
                        lock (_leaseGate)
                        {
                            _options = command.Options;
                            _enableVersion++;
                            ClearAutomaticRecovery();
                            _client = command.ClientId;
                            _enabled = true;
                            _enabledAt = Stopwatch.GetTimestamp();
                            RenewAutomaticLease(_enabledAt);
                        }
                        _automaticNeedsReview = false;
                        _message = "自动录制已启用，按学校时间等待计划";
                        break;
                    case "disable":
                        DisableAutomatic("自动录制已停用");
                        await StopAutomaticAsync("用户关闭自动录制"); break;
                    case RecordingContract.UpdateNextOptions:
                        // Scheduled starts take their snapshot under _gate. Never restart a live
                        // worker, renew a lease, or rewrite the skip ledger for a settings edit.
                        lock (_leaseGate)
                        {
                            RequireNextOptions(command.ClientId);
                            if (enableVersion != _enableVersion)
                                throw new InvalidOperationException("自动录课状态已变化，请重新核对设置。");
                            _options = command.Options;
                        }
                        break;
                    case RecordingContract.CheckNextOptions:
                        // A lost reply must be reconcilable without reapplying the settings.
                        lock (_leaseGate)
                        {
                            RequireNextOptions(command.ClientId);
                            if (Volatile.Read(ref _enablePreparing) != 0)
                                throw new InvalidOperationException("正在检查录制设置，请稍后核对。");
                            if (_options != command.Options)
                                return new(Protocol.Version, request.RequestId, "Rejected", "RecordingOptionsDiffer",
                                    "自动录课使用的设置与本机不同。");
                        }
                        break;
                    case RecordingContract.SetBitrateBudgetAction:
                        SetNextRecordingBudget(command.MaximumMegabytesPerHour);
                        break;
                    case RecordingContract.ArchiveHistory:
                    case "skip-day":
                    case "resume-day":
                        if (!_valid) throw new InvalidDataException(_error);
                        _clock.Accept(_snapshot(), Elapsed, 0);
                        var reading = _clock.Read(Elapsed);
                        if (!reading.CanStart || reading.Now is not { } now) throw new InvalidOperationException("学校时间不可用，不能确定今天。");
                        var schoolDate = DateOnly.FromDateTime(now.Date);
                        if (command.Action != "resume-day" && (command.ExpectedDate != schoolDate ||
                            now.AddMilliseconds(reading.AgeMs).Date != now.Date))
                            return new(Protocol.Version, request.RequestId, "Rejected", "SchoolDateChanged",
                                "学校日期已变化，请重新确认。", Recording: State, Automatic: Automatic);
                        if (command.Action == RecordingContract.ArchiveHistory)
                        {
                            if (State.Active) throw new InvalidOperationException("请在本场录课保存后归档。");
                            var count = _ledger.Archive(schoolDate);
                            return Reply(request) with { Message = count == 0 ? "暂无可归档的往日记录。" : $"已归档 {count} 条往日记录，视频和原片保持不变。" };
                        }
                        _ledger.SkipDate(command.Action == "skip-day" ? schoolDate : null);
                        if (command.Action == "skip-day") await StopAutomaticAsync("今天不再录制");
                        break;
                    case "skip-next":
                        if (State is not { Active: true, Control.Owner: "Automatic" }) return UnboundSkip(request);
                        await StopAutomaticAsync("用户结束本节");
                        break;
                    case "skip-upcoming":
                        return UnboundSkip(request);
                    case RecordingContract.SkipPlannedUpcoming:
                        return SkipPlannedUpcoming(request, command.ExpectedOccurrence);
                    case RecordingContract.ResumeSkippedDay:
                    case RecordingContract.RestoreSkippedLesson:
                        return RestoreAutomatic(request, command);
                }
            }
            return Reply(request);
        }
        catch (ManualRecordingDenied error)
        { return new(Protocol.Version, request.RequestId, "Rejected", error.Code, error.Message, Recording: State, Automatic: Automatic); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return OperationFailed(request, error.Message); }
        finally { _gate.Release(); }
    }

    // Called under _gate and _leaseGate, both before and after the asynchronous probe.
    private void RequireNextOptions(Guid client)
    {
        RequireEnableOwner(client);
        if (!_enabled || _options is null || client == Guid.Empty || _client != client)
            throw new InvalidOperationException("自动录课已关闭或管理会话已变化。");
        if (_automaticRecoveryUntil != 0 || Stopwatch.GetTimestamp() >= _appLease)
            throw new InvalidOperationException("自动录课连接尚未确认，请恢复连接后重试。");
    }

    private void SetNextRecordingBudget(int? maximumMegabytesPerHour)
    {
        if (maximumMegabytesPerHour is not int budget || !RecordingContract.IsRecordingBudget(budget))
            throw new InvalidDataException("请选择有效的每小时录制体积。");
        if (Volatile.Read(ref _enablePreparing) != 0)
            throw new InvalidOperationException("正在启用自动录课，请稍后再更新下一场设置。");
        if (!_enabled) return;

        lock (_leaseGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= _appLease || _automaticRecoveryUntil != 0 &&
                (now >= _automaticRecoveryUntil || !HasFreshRecoveryLease(now)))
                throw new InvalidOperationException("自动录课连接尚未确认，请恢复连接后重试。");
            if (_options is not { } options)
                throw new InvalidOperationException("自动录课设置尚未就绪，请稍后重试。");
            // An already-started Recorder owns its options, including pause and resume.
            _options = options with { MaximumMegabytesPerHour = budget };
        }
    }

    private HostResponse Reply(HostRequest request) => new(Protocol.Version, request.RequestId, "Succeeded", null, "录制状态", Recording: State, Automatic: Automatic);
    private HostResponse OperationFailed(HostRequest request, string message) => new(Protocol.Version, request.RequestId, "Rejected",
        "RecordingOperationFailed", message, Recording: State, Automatic: Automatic);
    private HostResponse RuntimeBusy(HostRequest request) => new(Protocol.Version, request.RequestId, "Rejected", "RuntimeOperationBusy",
        "正在切换运行环境，请等待操作结束。", Recording: State, Automatic: Automatic);
    private HostResponse UnboundSkip(HostRequest request) => new(Protocol.Version, request.RequestId, "Rejected", "RECORDING_UPCOMING_TARGET_REQUIRED",
        "请更新界面，重新核对要跳过的课次。", Recording: State, Automatic: Automatic);

    private HostResponse SkipPlannedUpcoming(HostRequest request, string? target)
    {
        HostResponse Refuse(string code = "RECORDING_UPCOMING_CHANGED",
            string message = "课表已变，本次未跳过。请核对更新后的课次。") =>
            new(Protocol.Version, request.RequestId, "Rejected", code, message, Recording: State, Automatic: Automatic);

        if (!RecordingContract.IsUpcomingTarget(target) || !_enabled || _automaticRecoveryUntil != 0 ||
            Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease) || _modePaused() || _remoteExamPaused() ||
            _runtimeGate.ExamRequested || Volatile.Read(ref _runtimeReserved) != 0)
            return Refuse();

        var frame = _snapshot();
        var elapsed = Elapsed;
        _clock.Accept(frame, elapsed, 0);
        var clock = _clock.Read(elapsed);
        if (!clock.CanStart || clock.Now is not { } now)
            return Refuse("RECORDING_UPCOMING_CLOCK_UNAVAILABLE", "学校时间尚未确认，本次未跳过。");
        var date = DateOnly.FromDateTime(now.Date);
        if (_ledger.Document.SkipDate == date) return Refuse();
        var source = _clock.Schedule is { } schedule && schedule.Date == date ? schedule : null;
        var plans = CalendarRecordingPlanner.Build(ReadBook(), date, source);
        // The plan read can take time. A task that has already reached its recording window
        // must not turn a delayed "skip upcoming" into a command against a current task.
        clock = _clock.Read(Elapsed);
        if (!clock.CanStart || Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease)) return Refuse();
        var effectiveNow = now.AddMilliseconds(clock.AgeMs);
        var next = SetUpcoming(plans, source, effectiveNow);
        var profile = source?.ProfileId ?? Guid.Empty;
        if (_ledger.Document.Entries.Any(e => e.Date == date &&
            e.SkipReceipt is { } receipt && receipt.ProfileId == profile && receipt.Occurrence == target))
            return Reply(request) with { Message = "已跳过" };
        if (next is null || UpcomingTarget(next, profile) != target)
        {
            var expected = plans.FirstOrDefault(p => CanRecordPlan(p, source) && p.Start <= effectiveNow && UpcomingTarget(p, profile) == target);
            if (expected is not null)
            {
                bool started = State is { Active: true, Control.Owner: "Automatic" } && _activePlan?.Key == expected.Key &&
                    (expected.Fixed || _activeProfile == profile);
                return Refuse("RECORDING_UPCOMING_STARTED", started ? "已开录，不可跳过。" : "已到录制时段，不可跳过。");
            }
            return Refuse();
        }
        _ledger.Add(profile, date, next, "Skipped", "用户跳过已核对的下一项录制", plans, skippedOccurrence: target);
        SetUpcoming(plans, source, effectiveNow);
        return Reply(request) with { Message = "已跳过" };
    }
    private sealed class ManualRecordingDenied(string code) : InvalidOperationException(code switch
    {
        "CLASSROOM_ACTION_DENIED" => "学校策略禁止本班发起手动录课。",
        "CLASSROOM_RECORDING_SOURCE_REQUIRED" => "请重新读取录制设备，确认本次录课实际使用的音源后再开始。",
        "CLASSROOM_USB_REQUIRED" => "请插入本班已登记的管理 U 盘，再开始录课。",
        _ => "请重新核对本班权限和本次录课设置。"
    })
    { public string Code { get; } = code; }

    private void RequireManualStart(HostRequest request, bool consume)
    {
        if (_classroomActions is null && request.NoiseAuthorization is not null)
            throw new ManualRecordingDenied("CLASSROOM_POLICY_CHANGED");
        if (_classroomActions?.AuthorizeManualRecordingStart(request, consume) is { } denied)
            throw new ManualRecordingDenied(denied);
    }
    private async Task PreflightAsync(RecordingOptions options)
    {
        if (RecordingContract.Validate(options) is { } error) throw new InvalidDataException(error);
        await using var probe = new RecorderProcess(_executable);
        RecordingEnvironment environment;
        try { environment = await probe.ProbeAsync(options.OutputDirectory, _preflightLifetime.Token); }
        catch (TimeoutException timeout) { throw new IOException("检查录制设备或保存位置超时，请确认设备和共享盘连接。", timeout); }
        if (!environment.Ready || !environment.Displays.Any(d => d.Id == options.Display)) throw new InvalidOperationException(environment.Error ?? "录制屏幕已断开。");
        if (options.Microphone && !environment.Microphones.Any(d => options.MicrophoneId == "default" || d.Id == options.MicrophoneId) ||
            options.SystemAudio && !environment.Speakers.Any(d => options.SpeakerId == "default" || d.Id == options.SpeakerId)) throw new InvalidOperationException("所选音源不可用，请重新配置录制设置。");
    }
    private async Task StartAsync(RecordingOptions options, RecorderControl control, Func<Task>? confirmStart = null)
    {
        _worker = new(_executable, _fixture);
        try { await _worker.StartAsync(options, control, confirmStart); }
        catch (Exception error) when (!_worker.StartMayHaveBeenSent &&
            error is (ManualRecordingDenied or AutomaticRecordingStartDeferred or AutomaticRecordingWindowEnded or RecorderBusyException))
        {
            // This worker only completed its idle handshake; no capture command was sent.
            if (error is ManualRecordingDenied) _worker.Fail(error.Message);
            else _worker.EndUnsentPreparation();
            await _worker.DisposeAsync();
            if (!_worker.Alive) _worker = null;
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { _worker.LoseReceipt(error.Message); throw; }
    }
    private async Task<bool> RetireAsync()
    {
        if (_worker is null) return true;
        await _worker.DisposeAsync();
        if (_worker.Alive) return false;
        _last = _worker.State;
        // A manual start may retire a just-finished automatic worker before
        // the next scheduler tick. Commit its final receipt before replacing
        // the worker, otherwise the execution stays Recording until restart.
        ObserveAutomaticState(_last);
        _worker = null;
        return true;
    }
    private void ObserveAutomaticState(RecordingState state)
    {
        if (_activePlan is not { } active || state.Control is not { Owner: "Automatic" } control || control.OccurrenceId != active.Key) return;
        var prior = _ledger.Document.Entries.Single(e => e.SessionId == control.SessionId);
        var expectedDirectory = _ledger.RecoveryHint(prior);
        bool confirmed = state.Phase == "Saved" && state.Bytes > 0 && state.OutputFile is { } output && Path.IsPathFullyQualified(output) &&
            (expectedDirectory is null || string.Equals(output,
                RecordingSessionEvidence.GetExpectedOutput(expectedDirectory, control.SessionId), StringComparison.OrdinalIgnoreCase));
        string phase = state.Phase switch { "Starting" => "Starting", "Recording" => "Recording", "Paused" or "Pausing" => "Paused",
            "Saving" => "Finalizing", "Saved" when confirmed => "Recorded", "Saved" or "Unconfirmed" => "Unconfirmed", _ => "Failed" };
        string? reason = phase == "Recorded" && prior.Phase != "Recorded"
            ? RecordingExecutionLedger.AppendDiagnostic(prior.Reason, "会话已结束，MP4 已保存并校验。")
            : phase == "Unconfirmed" ? RecordingExecutionLedger.AppendDiagnostic(prior.Reason, state.Error ?? "保存凭据不完整，结果待核对。") :
                phase == "Failed" ? state.Error :
                prior.Phase == "Starting" && phase == "Recording"
                    ? RecordingExecutionLedger.AppendDiagnostic(prior.Reason, "录制器已确认开始。") : null;
        if (phase != "Recorded") state = state with { OutputFile = null, RecoveryDirectory = expectedDirectory ?? state.RecoveryDirectory };
        _ledger.Update(control.SessionId, phase, reason, state);
        if (state.Phase == "Saved" && !confirmed)
        {
            const string explanation = "保存凭据不完整，结果待核对。";
            _worker?.RequireOutputVerification(control.SessionId, explanation);
            if (_last.Control?.Matches(control) == true)
                _last = state with { Phase = "Unconfirmed", Message = explanation, Error = explanation };
        }
        if (!state.Active) _activePlan = null;
    }
    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        long previous = Stopwatch.GetTimestamp();
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                // Command handlers legitimately own this gate while preparing or
                // finalizing a recorder. Their wait is not a pause of this loop.
                long observedTick = Stopwatch.GetTimestamp();
                await _gate.WaitAsync(_lifetime.Token);
                try
                {
                    await RunTickAsync(previous, observedTick);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    _error = error.Message;
                    DisableAutomatic("自动录制已停止，请核对记录后重新启用", needsReview: true);
                    try { await StopAutomaticAsync("调度或持久化失败"); } catch (Exception e) when (e is not OutOfMemoryException) { }
                }
                finally { previous = Stopwatch.GetTimestamp(); _gate.Release(); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task RunTickAsync(long previous, long observedTick)
    {
        if (_enabled && _enabledAt < previous && Stopwatch.GetElapsedTime(previous, observedTick) > TimeSpan.FromSeconds(5))
            BeginAutomaticRecovery(observedTick, observedTick);
        return TickAsync();
    }

    private void ReceiveAutomaticLease(long now)
    {
        if (_automaticRecoveryUntil != 0 && now >= _automaticRecoveryUntil) return;
        if (now < _appLease || _automaticRecoveryUntil != 0) RenewAutomaticLease(now);
        // The App may wake before the scheduler. Hold this same-client receipt until the next tick
        // decides whether the expired lease is eligible for bounded recovery.
        else _pendingAutomaticLease = now;
    }

    private void RenewAutomaticLease(long now)
    {
        Volatile.Write(ref _appLease, now + AutomaticLeaseTicks);
        _pendingAutomaticLease = 0;
        _leaseStopRequested = false;
    }

    private void BeginAutomaticRecovery(long started, long leaseSince)
    {
        lock (_leaseGate)
        {
            if (_automaticRecoveryUntil == 0)
            {
                _automaticRecoveryUntil = started + AutomaticRecoveryTicks;
                _message = "后台曾短暂停顿，正在重新确认连接和学校时间。";
            }
            _recoveryLeaseSince = Math.Max(_recoveryLeaseSince, leaseSince);
        }
        _clock.RequireFreshSamples();
    }

    private void ClearAutomaticRecovery()
    {
        lock (_leaseGate)
        {
            _automaticRecoveryUntil = _recoveryLeaseSince = _pendingAutomaticLease = _nextRecoveryProbe = 0;
            _recoveryProbed = _leaseStopRequested = false;
            _recoveryProbe = null;
        }
    }

    private void DisableAutomatic(string message, bool needsReview = false)
    {
        lock (_leaseGate)
        {
            _enabled = false;
            _enableVersion++;
            _nextBusyRetryAt = 0;
            ClearAutomaticRecovery();
        }
        _message = message;
        _automaticNeedsReview = needsReview;
    }

    private async Task UpdateAutomaticRecoveryAsync(SchoolClockReading reading)
    {
        if (!_enabled) return;
        string? stop = null;
        lock (_leaseGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (_automaticRecoveryUntil == 0 && now >= _appLease) BeginAutomaticRecovery(_appLease, _appLease);
            if (reading.DateNeedsReview || _automaticRecoveryUntil != 0 && now >= _automaticRecoveryUntil)
            {
                stop = reading.DateNeedsReview ? "学校日期发生跳变，请核对课表后重新启用自动录课。" :
                    "自动录课恢复等待超时，请核对学校时间和录制状态后重新启用。";
                DisableAutomatic(stop, needsReview: true);
            }
            else
            {
                if (now >= _appLease && !_leaseStopRequested)
                {
                    _leaseStopRequested = true;
                    if (State.Phase != "Saving") stop = "管理租约到期，保存已有录制";
                }
                if (_pendingAutomaticLease > 0 && _pendingAutomaticLease < _automaticRecoveryUntil &&
                    _pendingAutomaticLease + AutomaticLeaseTicks > now)
                    RenewAutomaticLease(_pendingAutomaticLease);
            }
        }
        if (stop is not null) await StopAutomaticAsync(stop);
    }

    private bool CompleteAutomaticRecovery()
    {
        if (!_recoveryProbed && State is not { Active: true, Control.Owner: "Automatic" } && _options is { } options)
        {
            if (Stopwatch.GetTimestamp() < _nextRecoveryProbe) return false;
            _message = "自动录课已开启，正在检查录制设备和保存位置。";
            _recoveryProbe ??= GetPreflightErrorAsync(options);
            if (!_recoveryProbe.IsCompleted) return false;
            string? error = _recoveryProbe.GetAwaiter().GetResult();
            _recoveryProbe = null;
            if (error is not null)
            {
                _nextRecoveryProbe = Stopwatch.GetTimestamp() + 3L * Stopwatch.Frequency;
                _message = "自动录课已开启，正在等待录制设备恢复。";
                _error = error;
                return false;
            }
            _recoveryProbed = true;
            _error = "";
            _clock.Accept(_snapshot(), Elapsed, 0);
        }
        return AutomaticModeAllowsStarting() && TryCompleteAutomaticRecovery();
    }

    private async Task<string?> GetPreflightErrorAsync(RecordingOptions options)
    {
        try { await PreflightAsync(options); return null; }
        catch (Exception error) when (error is not OutOfMemoryException) { return error.Message; }
    }

    private bool TryCompleteAutomaticRecovery()
    {
        lock (_leaseGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= _automaticRecoveryUntil || !HasFreshRecoveryLease(now) || !_clock.Read(Elapsed).CanStart)
                return false;
            ClearAutomaticRecovery();
            return true;
        }
    }

    private bool AutomaticModeAllowsStarting() =>
        !_modePaused() && !_remoteExamPaused() && !_runtimeGate.ExamRequested && Volatile.Read(ref _runtimeReserved) == 0;

    private bool HasFreshRecoveryLease(long now)
    {
        long deadline = Volatile.Read(ref _appLease);
        return now < deadline && deadline - AutomaticLeaseTicks >= _recoveryLeaseSince;
    }

    private async Task TickAsync()
    {
        _upcoming = new(null, Guid.Empty, "Pending");
        _clock.Accept(_snapshot(), Elapsed, 0);
        var reading = _clock.Read(Elapsed); var now = reading.Now;
        var state = State;
        ObserveAutomaticState(state);
        bool cleanupPending = _worker is not null && !State.Active && !await RetireAsync();
        // Cleanup may wait for the old process to exit. Charge that wait to
        // school-clock freshness and remaining course time, not a new duration.
        reading = _clock.Read(Elapsed); now = reading.Now;
        if (_worker is not null && State is { Active: true, Control: { Owner: "Manual" } manual } &&
            Stopwatch.GetTimestamp() >= Volatile.Read(ref _manualLease))
            await _worker.CommandAsync("stop", manual);
        await UpdateAutomaticRecoveryAsync(reading);
        reading = _clock.Read(Elapsed); now = reading.Now;
        if (cleanupPending)
        {
            // A final receipt can precede process cleanup. Wait without
            // disabling the scheduler or claiming/skipping the next lesson.
            if (_enabled) _message = "上一录制组件仍在清理，后续任务等待交接";
            return;
        }
        // Tighten an active deadline even while school clock continuity is being revalidated.
        if (_activePlan is { } active && _worker is not null && State.Control is { } currentControl && reading.Fresh && now is { } schoolNow)
        {
            var deadline = RecorderDeadline.After(TimeSpan.FromMilliseconds(Math.Max(0, (active.End - schoolNow).TotalMilliseconds - reading.AgeMs)));
            if (deadline < currentControl.HardDeadline)
            {
                if (deadline <= Stopwatch.GetTimestamp()) await StopAutomaticAsync("到达计划截止时间");
                else await _worker.CommandAsync("shorten", currentControl with { HardDeadline = deadline });
            }
        }
        if (!AutomaticModeAllowsStarting())
        {
            // Revalidate the owner and clock while the deliberate pause continues.
            TryCompleteAutomaticRecovery();
            // The remote exam path reserves an idle recorder and only blocks new starts.
            if (_modePaused() && State.Phase != "Saving") await StopAutomaticAsync("课堂模式暂停自动录制");
            return;
        }
        if (_enabled && _automaticRecoveryUntil != 0)
        {
            if (!HasFreshRecoveryLease(Stopwatch.GetTimestamp()))
            { _message = "自动录课已开启，正在等待原管理窗口重新连接。"; return; }
            if (!reading.CanStart)
            { _message = "自动录课已开启，正在重新核对学校时间。"; return; }
        }
        if (!_enabled || !reading.CanStart || now is null) { if (_enabled) _message = reading.Message; return; }
        DateOnly date = DateOnly.FromDateTime(now.Value.Date);
        if (_ledger.Document.SkipDate == date)
        {
            TryCompleteAutomaticRecovery();
            _message = "学校今天不再自动录制";
            await StopAutomaticAsync(_message);
            return;
        }
        bool recovered = _automaticRecoveryUntil != 0;
        if (recovered)
        {
            if (!CompleteAutomaticRecovery()) return;
            reading = _clock.Read(Elapsed);
            now = reading.Now!.Value;
            date = DateOnly.FromDateTime(now.Value.Date);
            if (_ledger.Document.SkipDate == date)
            { _message = "学校今天不再自动录制"; await StopAutomaticAsync(_message); return; }
        }
        var source = _clock.Schedule; if (source?.Date != date) source = null;
        var book = ReadBook();
        var plans = CalendarRecordingPlanner.Build(book, date, source);
        if (_activePlan is { } ongoing)
        {
            var replacement = RecordingPlanner.FindReplacement(plans, ongoing, source?.ProfileId == _activeProfile);
            if (replacement is null)
            {
                // The old task is no longer admitted. Retain its identity while
                // it finalizes, but do not let its former future end cause a
                // due replacement to be permanently marked as occupied/skipped.
                _activePlan = ongoing with { Selected = false, End = now.Value < ongoing.End ? now.Value : ongoing.End };
                await StopAutomaticAsync("课表、规则、暂停或档案发生变化，本节不再执行");
            }
            else if (replacement.End < ongoing.End) _activePlan = ongoing with { End = replacement.End };
        }
        var dueAt = now.Value.AddMilliseconds(reading.AgeMs);
        foreach (var plan in plans.Where(p => p.Selected && dueAt >= p.Start && !_ledger.Contains(source?.ProfileId ?? Guid.Empty, p, plans)))
        {
            reading = _clock.Read(Elapsed);
            if (!reading.CanStart) break;
            if (!plan.Fixed && (source is null || !source.Enabled || !source.ClockVerified)) continue;
            if (RecordingWindowEnded(plan, now.Value.AddMilliseconds(reading.AgeMs)))
            { _ledger.Add(source?.ProfileId ?? Guid.Empty, date, plan, plan.Conflict ? "Conflict" : "Missed", plan.Conflict ? plan.Reason : "有效录制时段已结束，不补录", plans); continue; }
            if (plan.Conflict) continue;
            var occupied = State;
            bool workerAlive = _worker is { Alive: true };
            if (occupied.Active || workerAlive)
            {
                if (!occupied.Active || CanWaitForAutomaticHandoff(occupied, _activePlan, plan, now.Value.AddMilliseconds(reading.AgeMs),
                    _activeProfile, source?.ProfileId ?? Guid.Empty))
                { _message = "上一场录制正在收尾，后续任务等待交接。"; return; }
                _ledger.Add(source?.ProfileId ?? Guid.Empty, date, plan, "Skipped", "录制器被手动或上一会话占用，本次不再补开", plans); continue;
            }
            if (Stopwatch.GetTimestamp() < _nextBusyRetryAt)
            { _message = "另一录制组件正在收尾，后续任务等待交接。"; return; }
            if (!await RetireAsync()) break;
            reading = _clock.Read(Elapsed);
            if (!reading.CanStart || reading.Now is not { } checkedNow || !AutomaticModeAllowsStarting() ||
                Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease)) break;
            var effectiveNow = checkedNow.AddMilliseconds(reading.AgeMs);
            if (DateOnly.FromDateTime(effectiveNow.Date) != date) break;
            if (RecordingWindowEnded(plan, effectiveNow))
            {
                _ledger.Add(source?.ProfileId ?? Guid.Empty, date, plan, "Missed", "正式课时或有效录制时段已结束，不补录", plans);
                continue;
            }
            var limit = plan.End - effectiveNow;
            var hardDeadline = RecorderDeadline.After(limit);
            string startReason = recovered && effectiveNow > plan.Lesson.Start
                ? $"恢复后于学校时间 {effectiveNow:HH:mm:ss} 开始录制剩余课时，等待录制器确认"
                : "启动意图已保存，等待录制器确认";
            if (!string.IsNullOrEmpty(plan.OverlapNotice)) startReason += "；" + plan.OverlapNotice;
            var entry = _ledger.Add(source?.ProfileId ?? Guid.Empty, date, plan, "Starting", startReason, plans, recordingRoot: _options!.OutputDirectory);
            _activePlan = plan; _activeProfile = source?.ProfileId ?? Guid.Empty;
            var owner = new RecorderControl("Automatic", entry.SessionId, entry.Key, hardDeadline, RecorderDeadline.After(TimeSpan.FromSeconds(8)));
            try
            {
                await StartAsync(_options!, owner, () => ConfirmAutomaticStartAsync(plan, source?.ProfileId, date, hardDeadline));
                _nextBusyRetryAt = 0;
            }
            catch (AutomaticRecordingWindowEnded error)
            { _ledger.Update(entry.SessionId, "Missed", error.Message); _activePlan = null; }
            catch (Exception error) when (_worker?.StartMayHaveBeenSent != true &&
                error is (AutomaticRecordingStartDeferred or RecorderBusyException))
            {
                // The callback runs before writing the start command. Replan the still-unstarted lesson on the next tick.
                _ledger.WithdrawUnsentStart(entry.SessionId);
                _activePlan = null;
                if (error is RecorderBusyException)
                {
                    _nextBusyRetryAt = RecorderDeadline.After(TimeSpan.FromSeconds(1));
                    _message = "另一录制组件正在收尾，后续任务等待交接。";
                }
                else _message = "启动期间状态发生变化，正在重新核对录课安排。";
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { ObserveAutomaticState(State); }
            break;
        }
        var next = SetUpcoming(plans, source, now.Value.AddMilliseconds(_clock.Read(Elapsed).AgeMs));
        _message = State is { Active: true, Control.Owner: "Automatic" } ? AutomaticRecordingMessage(State) :
            next is null ? "自动录制已启用，本日暂无待开始任务" : $"下次自动录制：{next.Lesson.Subject} · 学校时间 {next.Start:HH:mm:ss}，可跳过下一项";
    }

    private async Task ConfirmAutomaticStartAsync(PlannedRecording plan, Guid? profile, DateOnly date, long hardDeadline)
    {
        // Keep the same unstarted worker while confirming fresh school time.
        // A slow hello can age the old sample out without changing the lesson.
        long confirmUntil = RecorderDeadline.After(TimeSpan.FromSeconds(2));
        while (true)
        {
            _clock.Accept(_snapshot(), Elapsed, 0);
            var reading = _clock.Read(Elapsed);
            DateTimeOffset? now = reading.Fresh ? reading.Now?.AddMilliseconds(reading.AgeMs) : null;
            if (Stopwatch.GetTimestamp() >= hardDeadline || now is { } current && RecordingWindowEnded(plan, current))
                throw new AutomaticRecordingWindowEnded();
            if (reading.DateNeedsReview || now is { } known && DateOnly.FromDateTime(known.Date) != date ||
                _ledger.Document.SkipDate == date || !AutomaticModeAllowsStarting() ||
                Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease))
                throw new AutomaticRecordingStartDeferred();
            if (reading.CanStart)
            {
                if (now is not { } admitted || admitted < plan.Start ||
                    !MatchesLatestAutomaticPlan(plan, profile, date) || !_clock.Read(Elapsed).CanStart ||
                    !AutomaticModeAllowsStarting() || Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease))
                    throw new AutomaticRecordingStartDeferred();
                return;
            }
            if (Stopwatch.GetTimestamp() >= confirmUntil) throw new AutomaticRecordingStartDeferred();
            await Task.Delay(200);
        }
    }
    private bool MatchesLatestAutomaticPlan(PlannedRecording plan, Guid? profile, DateOnly date)
    {
        var source = _clock.Schedule;
        if (source?.Date != date) source = null;
        if (!plan.Fixed && source?.ProfileId != profile) return false;
        return CalendarRecordingPlanner.Build(ReadBook(), date, source).Any(current => CanRecordPlan(current, source) &&
            current.Key == plan.Key && current.Start == plan.Start && current.End == plan.End);
    }

    private static bool RecordingWindowEnded(PlannedRecording plan, DateTimeOffset now) =>
        now >= plan.Lesson.End || now >= plan.End;

    private sealed class AutomaticRecordingWindowEnded() : InvalidOperationException("录制器准备期间已超过正式课时或有效录制时段，本次没有开录。");
    private sealed class AutomaticRecordingStartDeferred() : InvalidOperationException("启动期间学校时间、录制授权或课堂模式已变化，本次没有开录。");

    internal static string AutomaticRecordingMessage(RecordingState state)
    {
        const string prefix = "正在录制；";
        return state is { Phase: "Recording", Control.Owner: "Automatic" } &&
            state.Message is { } message && message.StartsWith(prefix, StringComparison.Ordinal)
            ? "正在自动录制；" + message[prefix.Length..]
            : "正在自动录制；暂停不会延长截止";
    }
    private async Task StopAutomaticAsync(string reason)
    {
        if (_worker is not null && State is { Active: true, Control: { Owner: "Automatic" } c })
        {
            // Persist the reason first. Even if this fails, always attempt to stop this exact session.
            try { MarkAutomaticFinalizing(c, reason); }
            finally { await _worker.CommandAsync("stop", c); }
        }
    }
    private void MarkAutomaticFinalizing(RecorderControl control, string reason)
    {
        var prior = _ledger.Document.Entries.Single(e => e.SessionId == control.SessionId);
        string combined = prior.Reason.Contains(reason, StringComparison.Ordinal) ? prior.Reason :
            RecordingExecutionLedger.AppendDiagnostic(prior.Reason, reason);
        _ledger.Update(control.SessionId, "Finalizing", combined, State);
    }
    // A withdrawn task is already stopping: its old ordering/profile no longer
    // defines which new plan may wait. Continuing tasks retain those guards.
    internal static bool CanWaitForAutomaticHandoff(RecordingState state, PlannedRecording? previous,
        PlannedRecording next, DateTimeOffset now, Guid previousProfile, Guid nextProfile)
    {
        if (now < next.Start || RecordingWindowEnded(next, now)) return false;
        if (state.Control is { Owner: "Manual" }) return state.Phase == "Saving";
        return state.Control is { Owner: "Automatic" } && previous is not null &&
            state.Control.OccurrenceId == previous.Key && previous.Key != next.Key &&
            (previous.End <= now || state.Phase == "Saving") &&
            (!previous.Selected || (previous.Fixed || next.Fixed || previousProfile == nextProfile) && previous.Lesson.Start < next.Lesson.Start);
    }
    public async Task PauseForClassroomModeAsync(Guid? expectedSession, Action commitPause)
    {
        await _gate.WaitAsync();
        try
        {
            var actual = RecordingContract.InterruptibleAutomaticSession(State);
            if (actual != expectedSession)
                throw new InvalidOperationException("当前录课已变化，请重新核对要结束的课程。");
            commitPause();
            if (actual.HasValue) await StopAutomaticAsync("课堂模式暂停自动录制");
        }
        finally { _gate.Release(); }
    }
    public async Task<IDisposable> ReserveIdleForRuntimeAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_stopping || Volatile.Read(ref _runtimeReserved) != 0 ||
                !CanReserveForRuntime(State, _worker is { Alive: true }))
                throw new RemoteExamException("RECORDING_BUSY");
            Volatile.Write(ref _runtimeReserved, 1);
            return new RuntimeOperationGate.Lease(() => Interlocked.Exchange(ref _runtimeReserved, 0));
        }
        finally { _gate.Release(); }
    }
    public static bool CanReserveForRuntime(RecordingState state, bool workerAlive) =>
        !workerAlive && state.Phase is "Idle" or "Saved" or "Failed" or "Unconfirmed";

    public async Task<IDisposable> FinishAndReserveForExamAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        bool saving = false;
        bool ownsReservation = false;
        try
        {
            if (_stopping || Volatile.Read(ref _runtimeReserved) != 0) throw new RemoteExamException("RECORDING_BUSY");
            Volatile.Write(ref _runtimeReserved, 1);
            ownsReservation = true;
            saving = State.Active;
            if (_worker is not null && State is { Active: true, Control: { } control } && State.Phase != "Saving")
            {
                if (control.Owner == "Automatic")
                    _ledger.Update(control.SessionId, "Finalizing", "学校切入考试，正常保存本节录制。", State);
                await _worker.CommandAsync("stop", control);
            }
        }
        catch { if (ownsReservation) Volatile.Write(ref _runtimeReserved, 0); throw; }
        finally { _gate.Release(); }
        try
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(60))
            {
                token.ThrowIfCancellationRequested();
                if (saving && State.Phase is "Failed" or "Unconfirmed") throw new RemoteExamException("RECORDING_SAVE_FAILED");
                if (CanReserveForRuntime(State, _worker is { Alive: true }))
                    return new RuntimeOperationGate.Lease(() => Interlocked.Exchange(ref _runtimeReserved, 0));
                await Task.Delay(100, token);
            }
            throw new RemoteExamException("RECORDING_SAVE_TIMEOUT");
        }
        catch { Volatile.Write(ref _runtimeReserved, 0); throw; }
    }
    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            lock (_leaseGate) _stopping = true;
            DisableAutomatic("后台正在停止。");
            _preflightLifetime.Cancel();
            if (_worker is not null && State.Active && State.Control is { } c)
            {
                try { await _worker.CommandAsync("stop", c); }
                catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException)
                { _error = "停止控制连接不可用，录制器将按原截止或控制租约自行结束。"; }
            }
        }
        finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        // Keep observing finalization to persist Recorded only after the worker confirms verified output.
        var wait = Stopwatch.StartNew();
        while (State.Active && wait.Elapsed < TimeSpan.FromMinutes(3)) await Task.Delay(100);
        _lifetime.Cancel();
        await _loop;
        await _reconciliation;
        if (_activePlan is not null && State.Control is { Owner: "Automatic" } c)
        {
            try
            {
                if (!State.Active) ObserveAutomaticState(State);
                else _ledger.Update(c.SessionId, "Interrupted", state: State);
            }
            catch (IOException) { }
        }
        if (_worker is not null) await _worker.DisposeAsync();
        _preflightLifetime.Dispose();
        _lifetime.Dispose();
    }
}
