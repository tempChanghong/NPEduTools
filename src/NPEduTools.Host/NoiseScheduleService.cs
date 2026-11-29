using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Host;

/// <summary>Owns scheduled sessions only. Policy leases live in memory; user skips live on disk.</summary>
public sealed partial class NoiseScheduleService : INpepNoiseSchedules, INpepStudyCapture, IAsyncDisposable
{
    private readonly NoiseService _noise;
    private readonly Func<SchoolClockFrame> _clock;
    private readonly Func<bool> _exam;
    private readonly TimeProvider _time;
    private readonly Action<string?>? _bindReports;
    private readonly Func<bool>? _statisticsReady;
    private readonly Action<Guid, JsonObject>? _studySession;
    private readonly long _origin;
    private readonly string _path;
    private readonly object _sync = new(), _journalLock = new();
    private SchoolClockTracker _tracker = new();
    private readonly Func<string> _modeSource;
    private string _mode = "Daily";
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Journal _journal = new(null, [], [], null, null);
    private sealed record CommandReceipt(string CommandId, string Outcome);
    private sealed record Journal(string? Scope, List<NoiseWindowBlock> Blocks, List<CommandReceipt> Commands, Guid? OwnedId, SchoolNoiseWindow? OwnedWindow, string OwnedMode = "Daily");
    private string? _scope, _version, _storeError;
    private bool _eligible;
    private double _confirmedAt = -1, _leaseMs;
    private EffectiveNoiseSchedule _policy = new("None", []);
    private Guid? _owned;
    private SchoolNoiseWindow? _ownedWindow;
    private sealed record DeviceRetry(SchoolNoiseWindow Window, string DeviceId, string Mode, double After);
    private DeviceRetry? _deviceRetry;
    private string _owner = "None", _reason = "NOT_ELIGIBLE";
    private bool _priority;
    public bool ScheduledDue(){lock(_sync){Tick();return _priority;}}
    private JsonObject? _receipt;
    public NoiseScheduleService(NoiseService noise, Func<SchoolClockFrame> clock, Func<bool> exam,
        string directory, TimeProvider? time = null, bool background = true, Action<string?>? bindReports = null, Func<bool>? statisticsReady = null, Func<string>? mode = null, Action<Guid, JsonObject>? studySession = null)
    {
        _modeSource = mode ?? (() => "Daily");
        _noise = noise; _clock = clock; _exam = exam; _time = time ?? TimeProvider.System;
        _origin = _time.GetTimestamp(); _path = Path.Combine(directory, "noise-schedule-state.json");
        _bindReports = bindReports;
        _statisticsReady = statisticsReady; _studySession = studySession;
        try
        {
            if (File.Exists(_path))
            {
                if (new FileInfo(_path).Length > 65536) throw new InvalidDataException();
                _journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(_path), Json) ?? throw new InvalidDataException();
                if (_journal.Blocks is null || _journal.Commands is null || _journal.Blocks.Count > 128 || _journal.Commands.Count > 32 ||
                    _journal.Blocks.Any(b => b is null || b.Window is null || b.Kind is not ("Skipped" or "Failed") || b.Window.End <= b.Window.Start || b.Window.Start.Offset != TimeSpan.Zero || b.Window.End.Offset != TimeSpan.Zero))
                    throw new InvalidDataException();
                if (_journal.Commands.Any(c => c is null || !Guid.TryParse(c.CommandId, out _) || c.Outcome is not ("ACCEPTED" or "REJECTED"))) throw new InvalidDataException();
                // A hard Host restart never revives the capture or the online lease.
                _journal = _journal with { OwnedId = null, OwnedWindow = null };
            }
        }
        catch (Exception e) when (StorageError(e)) { _storeError = "SCHEDULE_STORE_UNAVAILABLE"; }
        _noise.ManualStopping = Skip;
        _loop = background ? Task.Run(LoopAsync) : Task.CompletedTask;
    }
    private static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private double Elapsed => _time.GetElapsedTime(_origin).TotalMilliseconds;
    private static string MicrophoneKey(string? id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id ?? "")));
    private void Save(Journal? candidate = null)
    {
        if (_storeError is not null) return; // Retain the original file for diagnosis; never silently reset it.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var file = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { JsonSerializer.Serialize(file, candidate ?? _journal, Json); file.Flush(true); }
            File.Move(_path + ".tmp", _path, true);
        }
        catch (Exception e) when (StorageError(e)) { _storeError = "SCHEDULE_STORE_UNAVAILABLE"; }
    }
    private bool Skip(Guid id)
    {
        lock (_journalLock)
        {
            if (_journal.OwnedId != id || _journal.OwnedWindow is not { } w) return true;
            _journal.Blocks.Add(new(w, "Skipped", Mode: _journal.OwnedMode)); Trim(); Save();
            return _storeError is null;
        }
    }
    private void Trim()
    {
        // Keep the most recent windows. Old windows cannot overlap today's schedule.
        while (_journal.Blocks.Count > 128) _journal.Blocks.RemoveAt(0);
        while (_journal.Commands.Count > 32) _journal.Commands.RemoveAt(0);
    }
    public void Bind(string? scope, bool eligible)
    {
        lock (_sync)
        {
            _eligible = eligible && scope is not null;
            if (!_eligible) _confirmedAt = -1;
            if (_scope != scope)
            {
                if (_owned is { } id) _noise.StopScheduled(id);
                _owned = null; _ownedWindow = null; _deviceRetry = null; _confirmedAt = -1; _version = null;
                _policy = new("None", []); _scope = scope;
                _studySelected = false; _studySettings = null; _studyProbeComplete = false;
                _studyResumeReceipt = null;
                _bindReports?.Invoke(scope); // Fence the report outbox before a scheduled session can start.
                lock (_journalLock)
                {
                    if (_journal.Scope != scope) { _journal = new(scope, [], [], null, null); Save(); }
                }
            }
            if (!_eligible) _studyConfirmedAt = -1;
            if (!_eligible && _owned is { } current) _noise.StopScheduled(current);
            if (scope is null)
            {
                lock (_journalLock) { if (_journal.Scope is not null) { _journal = new(null, [], [], null, null); Save(); } }
            }
        }
    }
    public void Confirm(JsonObject response, TimeSpan roundTrip = default)
    {
        NpepNoiseScheduleProtocol.Validate("exchangeResponse", response);
        lock (_sync)
        {
            if (_studySelected || !_eligible || _scope is null || !response["confirmed"]!.GetValue<bool>()) return;
            double remainingMs = response["leaseSeconds"]!.GetValue<int>() * 1000d - roundTrip.TotalMilliseconds;
            if (roundTrip < TimeSpan.Zero || remainingMs <= 0) return;
            var p = response["policy"]!.AsObject();
            var rules = p["rules"]!.Deserialize<List<SchoolNoiseRule>>(Json)!;
            string source = p["source"]!.GetValue<string>();
            if (SchoolNoiseSchedule.Validate(new(source is "None" or "Disabled" ? "Disabled" : "Override", rules)) is not null) throw new NpepException("INVALID_RESPONSE");
            _policy = new(source, rules);
            _version = p["version"]!.GetValue<string>();
            _confirmedAt = Elapsed; _leaseMs = remainingMs;
            if (response["command"] is JsonObject command) Resume(command);
        }
    }
    private void Resume(JsonObject command, bool permitted = true, bool currentWindowOnly = false)
    {
        string id = command["commandId"]!.GetValue<string>();
        lock (_journalLock)
        {
            var previous = _journal.Commands.FirstOrDefault(c => c.CommandId == id);
            if (previous is not null) { _receipt = JsonSerializer.SerializeToNode(previous, Json)!.AsObject(); return; }
            var reading = _tracker.Read(TimeSpan.FromMilliseconds(Elapsed));
            var window = reading.Now is { Year: >= 2000 and <= 9998 } now ? ScheduleWindows(now).Current : null;
            bool valid = permitted && _version == command["version"]!.GetValue<string>() && window is not null && reading.Fresh &&
                ParseWindow(command["window"]!.AsObject()) == window;
            // Persist the consumption and removal together before any new capture.
            List<NoiseWindowBlock> remaining = [.. _journal.Blocks];
            if (valid)
            {
                if (currentWindowOnly)
                {
                    // A policy edit may split one previously stopped interval into several windows.
                    // Restore only the current slice and preserve stops in later slices.
                    remaining.Clear();
                    foreach (var block in _journal.Blocks)
                    {
                        if (block.Mode != _mode || !SchoolNoiseSchedule.Overlaps(block.Window, window!)) { remaining.Add(block); continue; }
                        if (block.Window.Start < window!.Start) remaining.Add(block with { Window = new(block.Window.Start, window.Start) });
                        if (block.Window.End > window.End) remaining.Add(block with { Window = new(window.End, block.Window.End) });
                    }
                    if (remaining.Count > 128) valid = false; // Never discard an unrelated stop to fit the journal.
                }
                else remaining.RemoveAll(b => b.Mode == _mode && SchoolNoiseSchedule.Overlaps(b.Window, window!));
            }
            var receipt = new CommandReceipt(id, valid ? "ACCEPTED" : "REJECTED");
            var candidate = _journal with { Blocks = valid ? remaining : _journal.Blocks, Commands = [.. _journal.Commands.TakeLast(31), receipt] };
            Save(candidate);
            if (_storeError is null)
            {
                _journal = candidate;
                if (valid) _tracker.ConfirmDate();
            }
            else receipt = receipt with { Outcome = "REJECTED" };
            _receipt = JsonSerializer.SerializeToNode(receipt, Json)!.AsObject();
        }
    }
    public void Tick()
    {
        lock (_sync)
        {
            var mode = _modeSource() == "Exam" ? "Exam" : "Daily";
            if (mode != _mode) { if (_owned is { } prior) _noise.StopScheduled(prior); _mode = mode; _tracker = new(); _studyConfirmedAt = -1; _confirmedAt = -1; _owned = null; _ownedWindow = null; _studyResumeReceipt = null; }
            if (_studySelected) _policy = new(_studySettings?.Noise.Enabled == true ? _studySource : "Disabled", _studySettings?.ForMode(_mode).Schedule.Rules ?? []);
            double elapsed = Elapsed;
            if (_policy.Source is "Grade" or "Class") _tracker.Accept(_clock(), TimeSpan.FromMilliseconds(elapsed), 0);
            var reading = _tracker.Read(TimeSpan.FromMilliseconds(elapsed));
            if (reading.Now is { Year: < 2000 or > 9998 })
            { _tracker.Unavailable("学校日期超出支持范围", TimeSpan.FromMilliseconds(elapsed)); reading = _tracker.Read(TimeSpan.FromMilliseconds(elapsed)); }
            var status = _noise.Snapshot();
            bool active = status.State is "Starting" or "Active" or "Stopping";
            // Completion/report callbacks still own this session until its task returns.
            // Do not overwrite its durable identity with a rejected, premature retry.
            if (_owned == status.SessionId && status.State == "Faulted" && _noise.CaptureBusy)
            { _reason = "CAPTURE_BUSY"; return; }
            if (_owned == status.SessionId && status.State == "Faulted" && !_noise.CaptureBusy && _ownedWindow is { } failed)
            {
                // Selection may already have changed after cleanup. The failure belongs
                // to the device that actually captured, not its replacement preference.
                if (_noise.RecoverableDeviceFailure(_owned) && status.DeviceId is { } disconnected)
                    _deviceRetry = new(failed, disconnected, _mode, elapsed + 5000);
                else
                    lock (_journalLock) { _journal.Blocks.Add(new(failed, "Failed", MicrophoneKey(status.DeviceId), _mode)); Trim(); Save(); }
                _owned = null;
            }
            // A former mode's scheduled capture may still be flushing after ownership
            // is revoked. It is busy, but must not be reported or adopted as manual.
            _owner = active ? status.SessionId == _owned ? "Schedule" : _noise.IsScheduledSession(status.SessionId) ? "None" : "Manual" : "None";
            List<NoiseWindowBlock> blocks;
            lock (_journalLock) blocks = [.. _journal.Blocks.Where(b => b.Mode == _mode)];
            bool lease = LeaseRemaining(elapsed) > 0;
            bool statisticsReady = _statisticsReady?.Invoke() != false;
            // Stopped is published before report/completion callbacks finish. Their
            // task still owns capture: do not journal a new, inevitably rejected start.
            bool finishing = !active && _noise.CaptureBusy;
            var input = new NoiseScheduleInput(_policy, reading, _eligible && (!_studyProbeRequired || _studyProbeComplete || _studySelected) && _storeError is null && statisticsReady, lease,
                !string.IsNullOrWhiteSpace(status.SelectedDeviceId), _exam() || _mode == "Exam" && !_studySelected, _owner, status.State == "Stopping" || finishing,
                MicrophoneKey(status.SelectedDeviceId), blocks);
            var priorityInput=input with {Owner="None",CaptureBusy=false};
            NoiseScheduleDecision priorityDecision;
            try{priorityDecision=_studySelected && _studySettings is not null?NoiseScheduleEvaluator.EvaluateStudy(priorityInput,_studySettings.ForMode(_mode)):NoiseScheduleEvaluator.Evaluate(priorityInput);}
            catch(ArgumentException){priorityDecision=new("Wait","SCHOOL_CLOCK_UNAVAILABLE",null);}
            _priority=priorityDecision.Action=="Start";
            _noise.SetScheduledPriority(_priority);
            NoiseScheduleDecision decision;
            try { decision = _studySelected && _studySettings is not null ? NoiseScheduleEvaluator.EvaluateStudy(input, _studySettings.ForMode(_mode)) : NoiseScheduleEvaluator.Evaluate(input); }
            catch (ArgumentException) { decision = new(_owner == "Schedule" ? "Stop" : "Wait", "SCHOOL_CLOCK_UNAVAILABLE", null); }
            _reason = _storeError ?? (!statisticsReady && _owner != "Manual" ? "STATISTICS_STORE_UNAVAILABLE" : decision.Reason);
            if (_reason == "WINDOW_ACTIVE" && status.State == "Starting") _reason = "CAPTURE_STARTING";
            if (decision.Action == "Keep" && _owned is { } continuing && _ownedWindow != decision.Window)
            {
                // A continuing capture adopts the newly applied window. STOP/failure records
                // and protection must describe that window, not the one used at startup.
                _noise.UpdateScheduledWindow(continuing, () =>
                {
                    lock (_journalLock)
                    {
                        _journal = _journal with { OwnedWindow = decision.Window }; Save();
                        if (_storeError is null) _ownedWindow = decision.Window;
                    }
                });
                if (_storeError is not null)
                { _reason = _storeError; _noise.StopScheduled(continuing); return; }
            }
            if (decision.Action == "Stop" && _owned is { } stopped) _noise.StopScheduled(stopped);
            if (decision.Action == "Start")
            {
                if (_deviceRetry is { } retry)
                {
                    if (retry.Window != decision.Window || retry.DeviceId != status.SelectedDeviceId || retry.Mode != _mode)
                        _deviceRetry = null;
                    else
                    {
                        _reason = "MICROPHONE_DISCONNECTED";
                        if (elapsed < retry.After) return;
                        _deviceRetry = retry with { After = elapsed + 5000 };
                        if (!_noise.IsMicrophonePresent(retry.DeviceId)) return;
                    }
                }
                var id = Guid.NewGuid(); _ownedWindow = decision.Window;
                lock (_journalLock) { _journal = _journal with { OwnedId = id, OwnedWindow = decision.Window, OwnedMode = _mode }; Save(); }
                if (_storeError is not null) return;
                if (_studySelected && _studyReportScope is not null && decision.Window is { } reportWindow)
                    _studySession?.Invoke(id, new JsonObject { ["scope"] = _studyReportScope.DeepClone(), ["policyVersion"] = _version, ["mode"] = _mode, ["clockSource"] = _mode == "Exam" ? "Windows" : "ClassIsland", ["window"] = Window(reportWindow) });
                var result = _noise.StartScheduled(id);
                if (result.Outcome == "Accepted") { _deviceRetry = null; _owned = id; _owner = "Schedule"; _reason = "CAPTURE_STARTING"; }
                else
                {
                    if (result.ErrorCode is "NoiseBusy" or "NoiseStateChanged") { _reason = "CAPTURE_BUSY"; return; }
                    _reason = "WINDOW_FAILED";
                    lock (_journalLock) { _journal.Blocks.Add(new(decision.Window!, "Failed", MicrophoneKey(status.SelectedDeviceId), _mode)); Trim(); Save(); }
                }
            }
        }
    }
    private static string Stamp(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
    private static SchoolNoiseWindow ParseWindow(JsonObject w) => new(
        DateTimeOffset.Parse(w["start"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal),
        DateTimeOffset.Parse(w["end"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal));
    private static JsonObject? Window(SchoolNoiseWindow? w) => w is null ? null : new() { ["start"] = Stamp(w.Start), ["end"] = Stamp(w.End) };
    // Called independently of the scheduler lock; capture -> journal is the established lock order for STOP.
    internal JsonObject? ProtectionWindow(Guid? session)
    { lock (_journalLock) return session is not null && _journal.OwnedId == session ? Window(_journal.OwnedWindow) : null; }
    public JsonObject Observe()
    {
        lock (_sync)
        {
            var reading = _tracker.Read(TimeSpan.FromMilliseconds(Elapsed));
            var windows = reading.Now is { Year: >= 2000 and <= 9998 } now ? ScheduleWindows(now) : new SchoolNoiseWindows(null, null);
            return new() { ["capability"] = "noise.schedule", ["version"] = _version, ["source"] = _policy.Source,
                ["owner"] = _owner, ["reason"] = _reason, ["schoolNow"] = reading.Now is { Year: >= 2000 and <= 9998 } n ? Stamp(n) : null,
                ["clockReady"] = reading.CanStart, ["dateNeedsReview"] = reading.DateNeedsReview,
                ["window"] = Window(windows.Current), ["next"] = Window(windows.Next),
                ["sessionId"] = _owner == "Schedule" ? _owned?.ToString("D") : null,
                ["leaseRemainingSeconds"] = Math.Max(0, (int)Math.Ceiling(LeaseRemaining(Elapsed) / 1000)),
                ["receipt"] = _receipt?.DeepClone() };
        }
    }
    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try { Tick(); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or NpepException) { _storeError = "SCHEDULE_STORE_UNAVAILABLE"; }
                await Task.Delay(TimeSpan.FromMilliseconds(500), _time, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); await _loop;
        lock (_sync) { _noise.ManualStopping = null; if (_owned is { } id) _noise.StopScheduled(id); }
        _stop.Dispose();
    }
}
