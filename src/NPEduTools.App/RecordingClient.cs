using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal enum SidebarStopPhase { Requesting, Saving, Saved, Failed, Unconfirmed, Rejected }
internal enum AutomaticReadState { Pending, Available, Unavailable }
internal sealed record SidebarStop(RecorderControl Target, SidebarStopPhase Phase, long RequestedAt);

/// <summary>UI client only. Host owns the recorder; no capture process is owned by the WPF dispatcher.</summary>
internal sealed class RecordingClient : IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Task _poll;
    private readonly Guid _client = Guid.NewGuid();
    private string? _pending;
    private bool _closing, _sending, _manualSending;
    private bool _lastConfirmedAutomaticOwned;
    private long _generation;
    public RecordingState State { get; private set; } = new("Idle", "准备录制");
    public bool StateAvailable { get; private set; }
    internal SidebarStop? StopFromSidebar { get; private set; }
    internal AutomaticReadState AutomaticRead { get; private set; }
    public bool AutomaticAvailable => AutomaticRead == AutomaticReadState.Available;
    private volatile bool _legacyPlanStatus;
    public AutomaticRecordingState Automatic { get; private set; } = new(false, Guid.Empty, "自动录制未启用", null, []);
    internal bool AutomaticRestartNeedsEnable { get; private set; }
    public event Action<RecordingState>? Changed;
    public event Action<AutomaticRecordingState>? AutomaticChanged;
    public RecordingClient(Dispatcher dispatcher, string pipe)
    {
        _dispatcher = dispatcher;
        _pipe = pipe;
        _poll = Task.WhenAll(PollAsync(), RenewLeasesAsync());
    }
    public static async Task<RecordingEnvironment> ProbeAsync()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "Recorder", "NPEduTools.Recorder.exe");
        using var process = Process.Start(new ProcessStartInfo(executable, "--probe") { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true }) ?? throw new IOException("无法检测录制组件。");
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        await errors;
        if (process.ExitCode != 0) throw new IOException("无法检测录制设备。");
        return JsonSerializer.Deserialize<RecordingEnvironment>(await output, RecordingContract.Json) ?? throw new InvalidDataException();
    }
    private Task<HostResponse> RequestAsync(string capability, AutomaticRecordingCommand? automatic = null)
        => RequestAsync(new HostRequest(Protocol.Version, Guid.NewGuid(), capability, 15000, Automatic: automatic));
    private async Task<HostResponse> RequestAsync(HostRequest request, TimeSpan? replyTimeout = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(replyTimeout ?? TimeSpan.FromSeconds(18));
        return await HostClient.RequestAsync(_pipe, request, timeout.Token);
    }
    private async Task PollAsync()
    {
        try
        {
            string? statusAction = RecordingContract.ReadPlanStatus;
            while (!_lifetime.IsCancellationRequested)
            {
                long generation = _generation;
                try
                {
                    var response = await RequestAsync("recording.status", statusAction is null ? null : new(statusAction, _client));
                    // Downgrade read-only status requests only. Mutations must keep every reviewed field.
                    while (statusAction is not null && response.ErrorCode == "UnexpectedParameters")
                    {
                        _legacyPlanStatus = true;
                        statusAction = statusAction == RecordingContract.ReadPlanStatus ? RecordingContract.ReadRestoreOptions : null;
                        response = await RequestAsync("recording.status", statusAction is null ? null : new(statusAction, _client));
                    }
                    if (response.Outcome != "Succeeded" || response.Recording is null || response.Automatic is null)
                        throw new InvalidDataException("后台未返回完整的录课状态。");
                    await _dispatcher.InvokeAsync(() => { if (!_closing && !_sending && generation == _generation) Apply(response); },
                        DispatcherPriority.Normal, _lifetime.Token);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException)
                {
                    if (!_closing) await _dispatcher.InvokeAsync(() =>
                    {
                        if (!_closing && !_sending && generation == _generation) MarkUnavailable();
                    }, DispatcherPriority.Normal, _lifetime.Token);
                }
                await Task.Delay(500, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
    }
    private async Task RenewLeasesAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                long generation = 0;
                try
                {
                    // Each heartbeat starts on the UI dispatcher. A frozen or closed
                    // App cannot keep renewing. The Host qualifies the same client ID
                    // for both manual and automatic leases without changing ownership.
                    var lease = await _dispatcher.InvokeAsync(() =>
                    {
                        generation = _generation;
                        return RequestAsync(new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic", 3000,
                            Automatic: new("lease", _client)), TimeSpan.FromSeconds(4));
                    }, DispatcherPriority.Normal, _lifetime.Token).Task.Unwrap();
                    if (lease.Outcome != "Succeeded") throw new InvalidDataException("录课管理租约未确认。");
                }
                catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException)
                {
                    if (!_lifetime.IsCancellationRequested) await _dispatcher.InvokeAsync(() =>
                    {
                        if (_closing || _sending || generation != _generation) return;
                        _generation++;
                        MarkUnavailable();
                    }, DispatcherPriority.Normal, _lifetime.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
    }
    private void MarkUnavailable(RecordingState? previous = null, string? error = null)
    {
        StateAvailable = false;
        AutomaticRead = AutomaticReadState.Unavailable;
        if (StopFromSidebar is { Phase: SidebarStopPhase.Requesting } stop &&
            stop.Target.Matches((previous ?? State).Control))
            StopFromSidebar = stop with { Phase = SidebarStopPhase.Unconfirmed };
        // Preserve the last control/session for reconciliation; do not invent a
        // stopped/failed recorder or use an optimistic command phase as evidence.
        State = (previous ?? State) with { Message = "录制后台连接中断，当前状态未知。", Error = error };
        Changed?.Invoke(State);
        AutomaticChanged?.Invoke(Automatic with { Message = "录制后台连接中断；等待重新连接", Error = "失联期间录制器仍受截止及租约保护。" });
    }
    private void Apply(HostResponse response)
    {
        if (response.Recording is { } recording) RecordingContract.ValidateState(recording);
        // Validate before publishing: a corrupt history must not reach the
        // page's collection renderer or become the cached recovery snapshot.
        if (response.Automatic is { } snapshot &&
            (snapshot.Recent is null || snapshot.Recent.Any(entry => entry is null)))
            throw new InvalidDataException("后台录课记录格式无效；当前状态未确认。");
        if (response.Automatic is { } auto)
        {
            if (response.Outcome == "Succeeded" && response.Recording is not null)
            {
                if (auto is { Enabled: false, NextState: "Disabled", ClientId: var owner } && owner == Guid.Empty)
                {
                    // An explicit disable retains the owner. Only the fresh Host baseline
                    // after our own confirmed session can prove that authorization was lost.
                    AutomaticRestartNeedsEnable |= _lastConfirmedAutomaticOwned;
                }
                else AutomaticRestartNeedsEnable = false;
                _lastConfirmedAutomaticOwned = auto.Enabled && auto.ClientId == _client;
            }
            AutomaticRead = AutomaticReadState.Available;
            Automatic = auto;
            if (!auto.Enabled && response.Outcome == "Succeeded") SetNextSettingsIssue(null);
            AutomaticChanged?.Invoke(auto);
        }
        else
        {
            AutomaticRead = AutomaticReadState.Unavailable;
            AutomaticChanged?.Invoke(Automatic with { Message = "后台未确认自动录课状态", Error = "等待完整状态回执。" });
        }
        if (response.Recording is not { } state)
        {
            StateAvailable = false;
            State = State with { Message = "后台未确认当前录制状态。", Error = "等待完整状态回执。" };
            Changed?.Invoke(State);
            return;
        }
        var sidebarStop = StopFromSidebar;
        bool original = sidebarStop?.Target.Matches(state.Control) == true;
        bool replacing = _pending == "stop" && sidebarStop?.Target.Matches(State.Control) == true &&
            !original && state.Active && state.Control is not null;
        // Once a different live recording is known, a delayed snapshot of the
        // original stop target must not replace the currently controlled session.
        if (original && State.Active && State.Control is not null && !sidebarStop!.Target.Matches(State.Control)) return;
        if (original && (sidebarStop!.Phase == SidebarStopPhase.Saved &&
            (state.Phase != "Saved" || string.IsNullOrWhiteSpace(state.OutputFile)) ||
            sidebarStop.Phase == SidebarStopPhase.Saving && state.Phase is ("Starting" or "Recording" or "Paused" or "Pausing")))
            return;
        bool expected = state.Phase is "Failed" or "Saved" or "Unconfirmed" || _pending switch
        {
            "start" or "resume" => state.Phase is "Starting" or "Recording",
            "pause" => state.Phase is "Pausing" or "Paused",
            "stop" => state.Phase is "Saving" or "Saved",
            _ => true
        };
        bool unconfirmed = !expected && !replacing && _pending == "stop" &&
            sidebarStop is { Phase: SidebarStopPhase.Requesting } && sidebarStop.Target.Matches(State.Control) &&
            Stopwatch.GetElapsedTime(sidebarStop.RequestedAt) >= TimeSpan.FromSeconds(8);
        if (!expected && !replacing && !unconfirmed) return;
        if (original)
        {
            var phase = state.Phase switch
            {
                "Saving" => SidebarStopPhase.Saving,
                "Saved" => string.IsNullOrWhiteSpace(state.OutputFile) ? SidebarStopPhase.Unconfirmed : SidebarStopPhase.Saved,
                "Unconfirmed" => SidebarStopPhase.Unconfirmed,
                "Failed" => SidebarStopPhase.Failed,
                _ => unconfirmed ? SidebarStopPhase.Unconfirmed : sidebarStop!.Phase
            };
            StopFromSidebar = sidebarStop! with { Phase = phase };
        }
        else if (_pending == "stop" && sidebarStop?.Phase == SidebarStopPhase.Requesting)
            StopFromSidebar = sidebarStop with { Phase = SidebarStopPhase.Unconfirmed };
        _pending = null; StateAvailable = true; State = state; Changed?.Invoke(state);
    }
    internal HostRequest CreateManualStart(RecordingOptions options) =>
        new(Protocol.Version, Guid.NewGuid(), "recording.command", 15000, Recording: new("start", options, ClientId: _client));
    internal Task<string?> StartPreparedAsync(HostRequest request, Func<Task<bool>> checkBeforeSend) =>
        SendManualAsync("start", request, checkBeforeSend);
    public Task SendAsync(string action, RecordingOptions? options = null) =>
        SendManualAsync(action, new(Protocol.Version, Guid.NewGuid(), "recording.command", 15000,
            Recording: new(action, options, action == "start" ? null : State.Control, _client)), null);
    internal Task SendFromSidebarAsync(string action, RecorderControl target, string phase) =>
        SendManualAsync(action, new(Protocol.Version, Guid.NewGuid(), "recording.command", 15000,
            Recording: new(action, Control: target, ClientId: _client)), null, phase);
    private async Task<string?> SendManualAsync(string action, HostRequest request, Func<Task<bool>>? checkBeforeSend,
        string? sidebarPhase = null)
    {
        var expected = sidebarPhase is null ? State.Control : request.Recording!.Control;
        if (_closing || !StateAvailable || _manualSending || _pending is not null || State.Busy && action != "stop") return null;
        if (sidebarPhase is not null && (expected?.Matches(State.Control) != true || State.Phase != sidebarPhase)) return null;
        // Coalesce manual double taps, but do not drop the first manual action
        // merely because an automatic operation is waiting for its receipt.
        _manualSending = true;
        var previous = State;
        bool sidebarStop = sidebarPhase is not null && action == "stop";
        bool entered = false;
        try
        {
            await _commands.WaitAsync(_lifetime.Token);
            entered = true;
            if (_closing || !StateAvailable) return null;
            if (checkBeforeSend is not null && !await checkBeforeSend()) return null;
            if (_closing || !StateAvailable) return null;
            // The queue may span a lesson handoff. Never retarget the user's
            // action to that new session; lease renewal alone is not a handoff.
            if ((expected is null ? State.Control is not null : !expected.Matches(State.Control)) ||
                action == "start" && State.Active || State.Busy && action != "stop" ||
                sidebarPhase is not null && State.Phase != sidebarPhase)
            {
                State = State with { Error = "录制会话或状态已变化，本次操作未执行，请确认当前会话后重试。" };
                Changed?.Invoke(State);
                return null;
            }
            previous = State;
            _generation++;
            _sending = true; _pending = action;
            if (sidebarStop) StopFromSidebar = new(expected!, SidebarStopPhase.Requesting, Stopwatch.GetTimestamp());
            State = State with { Phase = action switch { "start" or "resume" => "Starting", "pause" => "Pausing", _ => "Saving" }, Message = "后台正在处理录制操作…" };
            Changed?.Invoke(State);
            var response = await RequestAsync(request);
            if (_closing) return null;
            if (action == "start" && response is { Outcome: "Rejected", ErrorCode: "CLASSROOM_ACTION_DENIED"
                or "CLASSROOM_RECORDING_SOURCE_REQUIRED" or "CLASSROOM_USB_REQUIRED" or "CLASSROOM_POLICY_CHANGED" or "MANAGEMENT_REQUIRED" })
            {
                _pending = null;
                if (response.Recording is not null) Apply(response);
                else MarkUnavailable(previous);
                return "本次录课未开始。" + response.Message;
            }
            if (response.Recording is null)
                throw new InvalidDataException("后台未返回录制状态；" + response.Message);
            if (response.Outcome != "Succeeded")
            {
                _pending = null;
                if (sidebarStop)
                {
                    StopFromSidebar = StopFromSidebar! with { Phase = SidebarStopPhase.Rejected };
                    if (expected!.Matches(response.Recording.Control))
                        response = response with { Recording = response.Recording with { Error = response.Message } };
                }
                Apply(response);
                if (sidebarStop) return null;
                throw new InvalidOperationException(response.Message);
            }
            Apply(response);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _pending = null;
            if (_closing) return null;
            if (sidebarStop && StopFromSidebar is { Phase: SidebarStopPhase.Requesting } stop)
                StopFromSidebar = stop with { Phase = SidebarStopPhase.Unconfirmed };
            if (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException)
                MarkUnavailable(previous, "本次操作未确认；" + error.Message);
            else { State = State with { Message = "录制操作未确认，请查看后台状态", Error = error.Message }; Changed?.Invoke(State); }
        }
        // Heartbeats run while a command is pending. Queries started during that
        // command must not overwrite its receipt when they complete later.
        finally
        {
            if (entered) { _generation++; _sending = false; _commands.Release(); }
            _manualSending = false;
        }
        return null;
    }
    public async Task<string> SetAutomaticAsync(string action, RecordingOptions? options = null, string? expectedOccurrence = null, Guid? reviewedSession = null, DateOnly? expectedDate = null)
    {
        if (_closing) return "";
        if (action == "skip-day")
        {
            // Bind before queuing behind another command, including the no-active-session case.
            if (_legacyPlanStatus) throw new InvalidOperationException("请更新录课后台后再跳过今天的录课。");
            expectedDate ??= Automatic.Ledger?.SchoolDate;
            if (expectedDate is null) throw new InvalidOperationException("请等待后台确认学校日期后再跳过。");
        }
        await _commands.WaitAsync(_lifetime.Token);
        try
        {
            if (_closing) return "";
            _generation++; _sending = true;
            var response = await RequestAsync("recording.automatic", automatic: new(action, _client, options, expectedOccurrence, SessionId: reviewedSession, ExpectedDate: expectedDate));
            if (action == "skip-day" && response.ErrorCode == "InvalidAutomaticCommand")
                throw new InvalidOperationException("请更新录课后台后再跳过今天的录课。");
            bool restoring = action is RecordingContract.RestoreSkippedLesson or RecordingContract.ResumeSkippedDay;
            if (restoring && response.ErrorCode is "InvalidAutomaticCommand" or "InvalidRequest")
                throw new InvalidOperationException("当前后台不支持恢复，请更新录课后台。");
            if (reviewedSession.HasValue && response.ErrorCode == "InvalidAutomaticCommand")
                throw new InvalidOperationException("后台不支持核对当前录课，请更新后台后再操作。");
            if (_closing) return "";
            if (action == RecordingContract.SkipPlannedUpcoming && response.ErrorCode == "InvalidAutomaticCommand")
                throw new InvalidOperationException("旧服务不支持定点跳过，本次未跳过。");
            if (response.Automatic is null)
                throw new InvalidDataException("后台未返回自动录课状态；" + response.Message);
            Apply(response);
            if (response.Outcome != "Succeeded") throw new InvalidOperationException(response.Message);
            if ((action == RecordingContract.ResumeSkippedDay && response.Automatic.SkipDate == expectedDate) ||
                (action == RecordingContract.RestoreSkippedLesson && response.Automatic.Recent.Any(e => e.SessionId == reviewedSession)))
                throw new InvalidDataException("恢复结果与后台安排不一致。");
            return response.Message;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            string message = "暂时无法确认操作结果。请先核对自动录课安排和本场状态。";
            if (!_closing) MarkUnavailable(error: message);
            // The Host may have applied the command. Reconcile through polling, never replay it here.
            throw new IOException(message, error);
        }
        finally { _generation++; _sending = false; _commands.Release(); }
    }
    /// <summary>Ask the Host to re-verify one recent execution's evidence immediately.</summary>
    public async Task<bool> RecheckExecutionAsync(Guid sessionId)
    {
        if (_closing || sessionId == Guid.Empty) return false;
        try
        {
            await _commands.WaitAsync(_lifetime.Token);
            try
            {
                if (_closing) return false;
                _generation++; _sending = true;
                var response = await RequestAsync("recording.automatic",
                    new("recheck", _client, SessionId: sessionId));
                if (_closing) return false;
                if (response.ErrorCode == "InvalidAutomaticCommand")
                    throw new InvalidOperationException("当前后台不支持重新核对，请更新后台后重试。");
                if (response.Automatic is null)
                    throw new InvalidDataException("后台未返回自动录课状态；" + response.Message);
                Apply(response);
                if (response.Outcome != "Succeeded") throw new InvalidOperationException(response.Message);
                return true;
            }
            finally { _generation++; _sending = false; _commands.Release(); }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (_closing) return false;
            string message = "重新核对未确认；" + error.Message;
            MarkUnavailable(error: message);
            throw new IOException(message, error);
        }
    }
    // The protocol rejects unknown JSON fields. New actions use the existing Options
    // payload, so older Hosts can reject them without breaking ordinary status polling.
    internal string? NextSettingsIssue { get; private set; }
    internal event Action? NextSettingsChanged;
    internal void SetNextSettingsIssue(string? issue)
    {
        if (NextSettingsIssue == issue) return;
        NextSettingsIssue = issue;
        NextSettingsChanged?.Invoke();
    }

    internal async Task<string?> SyncAutomaticOptionsAsync(RecordingOptions options, bool checkOnly)
    {
        const string unknown = "自动录课尚未确认新设置，请重新核对。";
        if (_closing || !AutomaticAvailable) return unknown;
        if (!Automatic.Enabled || Automatic.ClientId != _client) return "自动录课管理状态已变化，请重新核对。";
        try
        {
            string action = checkOnly ? RecordingContract.CheckNextOptions : RecordingContract.UpdateNextOptions;
            var response = await RequestAsync("recording.automatic", new(action, _client, options));
            // Do not publish a stale recording snapshot over a newer pause/stop/poll.
            if (response.ErrorCode is "InvalidAutomaticCommand" or "InvalidRequest")
                return "当前后台不支持同步，重新开启自动录课后才会使用新设置。";
            if (response.ErrorCode == "RecordingOptionsDiffer")
                return "自动录课仍使用其他设置，请重新保存录制设置。";
            if (response.Outcome == "Rejected") return "自动录课未确认新设置。" + response.Message;
            return response.Outcome == "Succeeded" && response.Automatic is { Enabled: true } accepted &&
                accepted.ClientId == _client && AutomaticAvailable && Automatic.Enabled && Automatic.ClientId == _client
                ? null : unknown;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException or ObjectDisposedException)
        { return unknown; }
    }

    internal async Task<string?> UpdateAutomaticRecordingBudgetAsync(int maximumMegabytesPerHour)
    {
        const string unconfirmed = "自动录课尚未确认新档位，请重新连接后再保存一次。";
        if (_closing) return unconfirmed;
        try
        {
            // Keep the settings request off the pause/stop command queue and let
            // the Host order it against the next lesson taking its snapshot.
            var request = new HostRequest(Protocol.Version, Guid.NewGuid(), "recording.automatic", 4000,
                Automatic: new(RecordingContract.SetBitrateBudgetAction, _client, MaximumMegabytesPerHour: maximumMegabytesPerHour));
            var response = await RequestAsync(request, TimeSpan.FromSeconds(5));
            if (response.ErrorCode == "InvalidAutomaticCommand") return "当前后台不支持更新下一场录课的体积档位。";
            return response.Outcome == "Succeeded" ? null : "自动录课未确认新档位。" + response.Message;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // A lost reply does not prove the setting was rejected. Polling and
            // the lease continue independently of this settings operation.
            return unconfirmed;
        }
    }
    public async Task<bool> StopAndSaveAsync()
    {
        await SetAutomaticAsync("disable");
        if (!StateAvailable || !AutomaticAvailable || Automatic.Enabled) return false;
        var deadline = Stopwatch.StartNew();
        while (_pending is not null || State.Phase is "Starting" or "Pausing")
        { if (!StateAvailable || deadline.Elapsed > TimeSpan.FromSeconds(30)) return false; await Task.Delay(100); }
        if (!StateAvailable) return false;
        if (!State.Active) return State.Phase is "Idle" or "Saved";
        if (State.Phase != "Saving") await SendAsync("stop");
        while (State.Active) { if (!StateAvailable || deadline.Elapsed > TimeSpan.FromMinutes(3)) return false; await Task.Delay(100); }
        return StateAvailable && State.Phase == "Saved";
    }
    public void Detach() { if (_closing) return; _closing = true; _lifetime.Cancel(); }
    public async ValueTask DisposeAsync() { Detach(); await _poll; _lifetime.Dispose(); }
}
