using System.IO;
using System.Text.Json;
using System.Windows;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public sealed partial class StudyWindow : Window
{
    private readonly string _pipe;
    private readonly bool _manual;
    private readonly StudySurface _surface;
    private readonly StudyDisplayContinuation _continuation;
    public bool CanKeepAfterReadFailure => !_shutdown && IsVisible && _continuation.CanKeep;
    private StudyHostState? _state;
    private bool _shutdown;
    private Guid? _hideRequest;
    private readonly Guid _appInstance = Guid.NewGuid();
    private readonly StudyPresentationReporter _presentationReporter = new();
    private long _presentationSequence;
    public StudyPresentationPulse? PresentationPulse()
    {
        if (_state is not { Version: { } version, Window: { } window, Display: { } display } state ||
            state.Phase is not ("Preparing" or "Active" or "Ended")) return null;
        bool visible = !_shutdown && IsVisible && _surface.IsLoaded && _surface.IsVisible && WindowState != WindowState.Minimized;
        int? age = visible ? _surface.FreshRenderAgeMs : null;
        return new(display.InstanceId, _appInstance, ++_presentationSequence, version, window, state.Phase,
            visible ? age is null ? "Stale" : "Visible" : "Hidden", age);
    }
    public async Task ReportPresentationAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await _presentationReporter.ReportAsync(PresentationPulse,
                (request, token) => HostClient.RequestAsync(_pipe, request, token), _manual, timeout.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException or JsonException or UnauthorizedAccessException or TimeoutException) { }
        if(!_manual)await ReportSeatingAsync();
    }
    private CancellationTokenSource? _homeworkRead;
    private string? _homeworkKey;
    private StudyHomeworkSnapshot? _homeworkSnapshot;
    private string? _homeworkRetryKey;
    private long _homeworkRetryAt;
    public StudyWindow(string pipe, Action manage, bool muted = false, TimeProvider? time = null,bool manual=false)
    {
        _pipe = pipe; _manual=manual; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        _continuation = new(time);
        Left = Top = 0; Width = SystemParameters.PrimaryScreenWidth; Height = SystemParameters.PrimaryScreenHeight;
        ShowInTaskbar = false; Topmost = true; Title = manual?"NPEduTools · 手动自习":"NPEduTools · 学校自习";
        // A pending management hide can settle after shutdown. Do not navigate
        // back into the owning MainWindow once its presentation has been closed.
        _surface = new(HideAsync, () => { if (!_shutdown) manage(); }, muted, time, AuthorizeReminderAsync, manual ? EndAsync : null);
        Content = _surface;
        _surface.OpenBanjian = OpenBanjianAsync;
        if (FindBanjianCompanion() is { } companion) _surface.SetBanjianEditMode(companion.SupportsEdit);
        _surface.StageNotice.IsVisibleChanged += (_, _) =>
        {
            if (!_surface.StageNotice.IsVisible) return;
            bool hadWindow = _banjianProcess is not null || _borrowedBanjianWindow != 0;
            if (CloseBanjian()) _surface.SetBanjianStatus("已返回自习。");
            if (hadWindow) RestoreStudyWindow();
        };
        _surface.RefreshCompleted += () =>
        {
            if (IsVisible && !_continuation.CanKeep) HideDisplay();
            else if (!_manual && IsVisible && !_surface.WaitingForSync && _continuation.SchoolStatusStale)
                RetainAfterHostFailure();
            else CheckBanjian();
        };
        if (!manual)
        {
            _surface.SeatingUploadRequested += OpenSeatingUpload;
            _surface.SeatingRetryRequested += RetrySeating;
        }
        Activated += (_, _) =>
        {
            if (_shutdown || _banjianProcess is null && _borrowedBanjianWindow == 0) return;
            if (OwnedWindows.OfType<NoiseManagementDialog>().Any(dialog => dialog.IsVisible)) return;
            if (CurrentBanjianTarget() is not { } target || !CanRestoreBanjian(target)) return;
            if (_borrowedBanjianWindow != 0)
            {
                if (BorrowedBanjianAvailable()) BringBanjianToFront(_borrowedBanjianWindow);
            }
            else if (_banjianProcess is { } process)
            {
                nint handle = BanjianWindow(process);
                if (handle != 0) BringBanjianToFront(handle);
            }
        };
        Closing += (_, e) => { if (!_shutdown) { e.Cancel = true; _surface.ReturnError("请长按“临时使用电脑”收起展示。"); } };
    }
    public void Apply(StudyHostState state, NoiseState? noise, TimeSpan transportAge = default, StudyPhotoState? photos = null, NpepState? connection = null,
        NoiseCalibrationStatus? calibration = null)
    {
        _continuation.Observe(state, transportAge);
        if (!_continuation.CanKeep)
        {
            _state = null;
            HideDisplay();
            return;
        }
        ApplyState(state, noise, transportAge, photos, connection, calibration);
    }
    internal bool TryWaitForSchoolSync(HostResponse response, TimeSpan age)
    {
        if (_manual || _shutdown || !IsVisible || response.Outcome != "Succeeded" ||
            age < TimeSpan.Zero || age >= TimeSpan.FromSeconds(1.5) || response.Study is not { } state ||
            response.Npep is { } link && link is not { State: "ACTIVE", ReportingPaused: false, Busy: false, Connection: "ONLINE" or "OFFLINE" } ||
            !_continuation.TryWaitForSchoolSync(state)) return false;
        WaitForSync(state, state.Reason == "SCHOOL_CLOCK_UNAVAILABLE" ? "学校时间待确认，正在重连" : "学校连接中断，正在重连");
        return true;
    }
    internal void RetainAfterHostFailure()
    {
        if (!CanKeepAfterReadFailure) { HideDisplay(); return; }
        // A failed auxiliary request must not invalidate a still-fresh school status.
        if (_manual || _surface.WaitingForSync || !_continuation.SchoolStatusStale ||
            _state is not { Phase: "Preparing" or "Active" } state) return;
        if (!_continuation.TryWaitForHost()) { HideDisplay(); return; }
        WaitForSync(state, "本机后台暂未响应，正在重连");
    }
    private void WaitForSync(StudyHostState state, string title)
    {
        if (!_surface.WaitingForSync)
        {
            CloseBanjian();
            // Drop every capability and outstanding content read. The timer owns only the previous deadline.
            var unavailable = new StudyHostState(null, "UNAVAILABLE", "NOT_INTEGRATED", "NOT_INTEGRATED",
                "Blocked", "TEMPORARILY_UNAVAILABLE", false, null, null, null, null, Mode: state.Mode);
            ApplyState(unavailable, null, default, null, null, null);
        }
        _surface.ShowReconnect(title);
    }
    private void ApplyState(StudyHostState state, NoiseState? noise, TimeSpan transportAge, StudyPhotoState? photos,
        NpepState? connection, NoiseCalibrationStatus? calibration)
    {
        if (!_manual && _state?.Phase != state.Phase) _hideRequest = null;
        if (_state?.Display?.InstanceId != state.Display?.InstanceId || _state?.Window != state.Window ||
            _state?.Version != state.Version || _state?.Mode != state.Mode || _state?.Manual?.SessionId != state.Manual?.SessionId)
        { DismissSeatingUpload(); ResetSeating(scopeChanged: true); _hideRequest = null; _surface.ReturnError(null); _surface.SetBanjianStatus(null); }
        if (!state.ClockReady || state.PolicyState != "APPLIED" || state.Phase is not ("Preparing" or "Active")) DismissSeatingUpload();
        _state = state; _surface.Apply(state, noise, transportAge, connection, calibration);
        _surface.ApplyPhotos(photos);
        UpdateHomework(state); if(!_manual)UpdateSeating(state);
        CheckBanjian();
    }
    private void OpenSeatingUpload()
    {
        if (_shutdown || _manual || !IsVisible) return;
        _surface.OpenSeatingEditor(_pipe, this);
    }
    private void DismissSeatingUpload() => _surface.DismissSeatingEditor();
    public void HideDisplay() { CloseBanjian(); DismissSeatingUpload(); Hide(); _surface.Suspend(); _homeworkRead?.Cancel(); CancelSeatingRead(); }
    public void ShowDisplay()
    {
        if (_shutdown || _surface.WaitingForSync) return;
        if (!_continuation.CanKeep)
        {
            if (IsVisible) HideDisplay();
            return;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible)
        {
            // A Host-authorized return begins a new visible interaction. An earlier
            // uncertain hide must not deduplicate the user's next deliberate hide.
            if (_state?.Display?.Available == true) _hideRequest = null;
            Show();
        }
    }
    public void Shutdown() { _shutdown = true; CloseBanjian(); DismissSeatingUpload(); _homeworkRead?.Cancel(); CancelSeatingRead(); _seatingKey = null; _surface.ClearSeating(); _surface.Stop(); Close(); }
    private void UpdateHomework(StudyHostState state)
    {
        if (state.Homework is not { State: "READY", SnapshotId: { } id, Chunks: > 0 and <= 128 } homework)
        { _homeworkRead?.Cancel(); _homeworkKey = null; _homeworkSnapshot = null; return; }
        string key = $"{state.Display?.InstanceId}/{homework.Version}/{homework.Date}/{id}";
        if (_homeworkRetryKey == key && System.Diagnostics.Stopwatch.GetElapsedTime(_homeworkRetryAt).TotalSeconds < 5) return;
        if (_homeworkKey == key && _homeworkSnapshot is { } cached) { _surface.ApplyHomework(id, cached); return; }
        if (_homeworkKey == key && _homeworkRead is { IsCancellationRequested: false }) return;
        _homeworkRead?.Cancel(); _homeworkKey = key; _homeworkSnapshot = null;
        _homeworkRead = new(TimeSpan.FromSeconds(30));
        _ = ReadHomeworkAsync(key, homework, _homeworkRead);
    }
    private async Task ReadHomeworkAsync(string key, StudyHomeworkState homework, CancellationTokenSource cancellation)
    {
        try
        {
            using var buffer = new MemoryStream();
            for (int index = 0; index < homework.Chunks; index++)
            {
                var request = new HostRequest(1, Guid.NewGuid(), "study.homework", StudyHomework: new(homework.SnapshotId!, index));
                var reply = await HostClient.RequestAsync(_pipe, request, cancellation.Token);
                if (reply.RequestId != request.RequestId || reply.Outcome != "Succeeded" || reply.HomeworkChunk is not { } chunk ||
                    chunk.SnapshotId != homework.SnapshotId || chunk.Index != index || chunk.Count != homework.Chunks) throw new InvalidDataException();
                var bytes = Convert.FromBase64String(chunk.Data);
                if (bytes.Length is <= 0 or > 16384 || index < homework.Chunks - 1 && bytes.Length != 16384 || buffer.Length + bytes.Length > 2097152)
                    throw new InvalidDataException();
                buffer.Write(bytes);
            }
            var body = buffer.ToArray();
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)) != homework.SnapshotId) throw new InvalidDataException();
            var snapshot = StudyHomeworkContract.Parse(body);
            if (snapshot.Version != homework.Version || snapshot.Date != homework.Date) throw new InvalidDataException();
            if (!_shutdown && !cancellation.IsCancellationRequested && _homeworkKey == key)
            { _homeworkSnapshot = snapshot; _surface.ApplyHomework(homework.SnapshotId!, snapshot); }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException or FormatException)
        { if (_homeworkKey == key && ReferenceEquals(_homeworkRead, cancellation)) { _homeworkKey = null; _homeworkRetryKey = key; _homeworkRetryAt = System.Diagnostics.Stopwatch.GetTimestamp(); } }
        finally { if (ReferenceEquals(_homeworkRead, cancellation)) _homeworkRead = null; cancellation.Dispose(); }
    }
    private async Task<bool> AuthorizeReminderAsync(string phase, StudyHostState state)
    {
        if (state is not { Display: { } display, Window: { } window, Version: { } version }) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var reply = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), _manual?"manual.study.reminder":"study.reminder",
                TimeoutMs: 1000, StudyReminder: new(display.InstanceId, version, window, phase,
                    phase == "Discipline" ? state.Threshold?.DisciplineId : null,
                    phase == "Discipline" ? state.Threshold?.SessionId : null)), timeout.Token);
            return reply.Outcome == "Succeeded" && !_shutdown && IsVisible && WindowState != WindowState.Minimized && _surface.IsVisible;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException)
        { return false; } // Never replay an uncertain audio claim on another App instance.
    }
    private async Task EndAsync()
    {
        if(_state?.Manual is not {SessionId:not null} current)return;
        bool Current() => !_shutdown && _state?.Manual is { State: "Starting" or "Active" or "Stopping" } shown &&
            shown.InstanceId == current.InstanceId && shown.SessionId == current.SessionId;
        try{using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));var reply=await HostClient.RequestAsync(_pipe,new HostRequest(1,Guid.NewGuid(),"manual.study.command",
            ManualStudy:new("end",current.InstanceId,current.Revision,current.SessionId)),timeout.Token);
            if(Current() && reply.Outcome!="Succeeded")_surface.ReturnError(reply.Message);}
        catch(Exception e)when(e is IOException or OperationCanceledException or InvalidDataException or JsonException or UnauthorizedAccessException or TimeoutException)
        { if(Current())_surface.ReturnError("结束请求待确认，请核对后台状态；未停止其他会话。"); }
    }
    private async Task<bool> HideAsync()
    {
        if (_surface.WaitingForSync)
        {
            // No Host permission or IPC is needed to dismiss an inactive waiting page.
            if (!IsVisible || _shutdown) return false;
            HideDisplay();
            return true;
        }
        if (_state is not { Display: { } display, Window: { } window, Version: { } version }) return false;
        bool untilStart = StudyPresentationTiming.ScheduledPreparation(_state);
        var id = _hideRequest ??= Guid.NewGuid();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reply = await HostClient.RequestAsync(_pipe, new HostRequest(1, id, _manual?"manual.study.hide":"study.hide", StudyHide: new(display.InstanceId, version, window, untilStart)), timeout.Token);
            if (_shutdown || !IsVisible || _hideRequest != id || _state?.Display?.InstanceId != display.InstanceId || _state.Window != window || _state.Version != version) return false;
            _hideRequest = null;
            if (reply.Outcome == "Succeeded" && reply.Study is { PolicyState: "APPLIED", ClockReady: true,
                ProjectionPriority: false, Display: { Selected: true, Available: false } confirmation } confirmed &&
                StudyPresentationTiming.CanHideDisplay(confirmed) &&
                StudyPresentationTiming.ScheduledPreparation(confirmed) == untilStart &&
                confirmation.InstanceId == display.InstanceId && confirmed.Version == version && confirmed.Window == window &&
                double.IsFinite(confirmation.HiddenRemainingSeconds) && confirmation.HiddenRemainingSeconds>0 &&
                confirmation.HiddenRemainingSeconds <= (untilStart ? StudyPresentationTiming.ScheduledDisplayLeadSeconds :
                    _manual ? 10801 : StudyIdleReturn.DefaultSeconds))
            { _surface.ReturnError(null); HideDisplay(); return true; }
            _surface.ReturnError("后台尚未确认收起期限，请重试。");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException)
        {
            // Retain request id: uncertain transport must not create a renewed hide lease.
            if (!_shutdown && _hideRequest == id && _state?.Display?.InstanceId == display.InstanceId && _state.Window == window && _state.Version == version)
                _surface.ReturnError("后台连接待恢复，请重试。");
        }
        return false;
    }
}
