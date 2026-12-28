using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class StudySurface : UserControl
{
    public void ApplyPhotos(StudyPhotoState? photos)
    {
        string text = photos is null ? "摄像头状态待确认" : photos.State switch {
            "Capturing" => "正在处理照片",
            "Ready" => "按规则拍照 · 只拍单张照片，不连续录像",
            "WaitingPermission" => "正在等待学校允许拍照",
            "Faulted" => "照片功能暂不可用 · 噪音采样继续",
            _ => "当前无需拍照"
        };
        if (photos is { Pending: > 0 }) text += $" · 待上传 {photos.Pending} 张";
        PhotoSummary.Text = text;
        bool reviewPending = photos?.Reason == "PHOTO_QUEUE_REVIEW";
        if (reviewPending) text += " · 有照片待核对，原文件已保留";
        string? storageStatus = photos?.Reason switch
        {
            "PHOTO_JOURNAL_UNAVAILABLE" => "拍照冷却记录暂不可用",
            "PHOTO_JOURNAL_DAMAGED" => "拍照冷却记录待核对，已暂停拍照",
            _ when reviewPending => "有照片待核对",
            _ => null
        };
        if (photos?.Reason == "PHOTO_JOURNAL_UNAVAILABLE") text += " · 下次符合拍照条件时重试";
        PhotoStorageStatus.Text = storageStatus ?? "";
        PhotoStorageStatus.Visibility = storageStatus is null ? Visibility.Collapsed : Visibility.Visible;
        CameraIndicator.ToolTip = text;
        AutomationProperties.SetName(CameraIndicator, text);
        CameraIndicator.SetResourceReference(Border.BorderBrushProperty, photos?.State is "Capturing" or "Ready" ? "StudyCameraReady" : "StudyCameraIdle");
    }
    private readonly StudyPresentationTimeline _timeline;
    public event Action? RefreshCompleted;
    private readonly StudyReminderAudio _audio;
    private readonly Func<Task<bool>> _hide;
    private readonly Func<Task>? _end;
    private bool _endHold;
    private readonly Action _manage;
    private readonly Func<string, StudyHostState, Task<bool>>? _reminderPermission;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly TimeProvider _time;
    private NoiseState? _noise;
    private NpepState? _connection;
    private NoiseCalibrationStatus? _calibration;
    private NoiseState? _drawnNoise;
    private bool _drawnEstimated;
    private string? _shownNotice;
    private string? _returnError;
    private const double HoldSeconds = 2;
    private long? _holdAt;
    private bool _busy, _paused = true;
    private long? _renderedAt;
    public int? FreshRenderAgeMs => !_paused && _timeline.Fresh && _renderedAt is { } at &&
        _time.GetElapsedTime(at).TotalMilliseconds is >= 0 and < 1000 ? (int)_time.GetElapsedTime(at).TotalMilliseconds : null;
    private int _animationGeneration;
    private int _reminderGeneration;
    private readonly HashSet<Guid> _disciplineAttempts = [];
    private readonly Queue<Guid> _disciplineOrder = new();
    private string _edgeBand = "None";
    private SchoolNoiseWindow? _progressWindow;
    private int _progressStep = -1;

    public StudySurface(Func<Task> hide, Action manage, bool muted = false, TimeProvider? time = null,
        Func<string, StudyHostState, Task<bool>>? reminderPermission = null,Func<Task>? end=null)
        : this(async () => { await hide(); return true; }, manage, muted, time, reminderPermission, end) { }

    internal StudySurface(Func<Task<bool>> hide, Action manage, bool muted, TimeProvider? time,
        Func<string, StudyHostState, Task<bool>>? reminderPermission, Func<Task>? end)
    {
        _hide = hide; _end=end; _manage = manage; _reminderPermission = reminderPermission; _time = time ?? TimeProvider.System; _timeline = new(_time); _audio = new(muted);
        _displayClock = new(_time);
        _clockTimer.Tick += (_, _) => { _clockTimer.Stop(); RenderClock(); };
        InitializeComponent();
        InitializeHomework();
        Previous.Visibility = Next.Visibility = Visibility.Collapsed; PageLabel.Text = "";
        _timer.Tick += (_, _) => { Render(); RefreshCompleted?.Invoke(); };
        _holdTimer.Tick += async (_, _) =>
        {
            if (_holdAt is not { } at) return;
            if (!CanHold(_endHold)) { CancelHold(); return; }
            double seconds = _time.GetElapsedTime(at).TotalSeconds;
            var progress = _endHold ? EndHoldProgress : WaitingForSync ? ReconnectProgress : TemporaryHoldProgress;
            var button = _holdOwner!;
            progress.Width = Math.Max(0, button.ActualWidth - 28) * Math.Clamp(seconds / HoldSeconds, 0, 1);
            if (seconds < HoldSeconds) return;
            bool ending=_endHold; CancelHold(); if(ending)await EndStudyAsync();else await HideAsync();
        };
    }
    public void Apply(StudyHostState state, NoiseState? noise, TimeSpan transportAge = default, NpepState? connection = null,
        NoiseCalibrationStatus? calibration = null)
    {
        if (WaitingForSync)
        {
            CancelHold();
            ReconnectPanel.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Visible;
        }
        if (_timeline.State is not { } previous || previous.Phase != state.Phase || previous.Version != state.Version ||
            previous.Window != state.Window || previous.Display?.InstanceId != state.Display?.InstanceId || previous.ClockReady != state.ClockReady ||
            previous.Manual?.SessionId != state.Manual?.SessionId)
        { _reminderGeneration++; CancelHold(); }
        _clockTimer.Stop();
        _displayClock.Apply(state, transportAge);
        _paused = false; _timeline.Apply(state, transportAge); _noise = noise; _connection = connection; _calibration = calibration; _timer.Start(); Render();
    }
    internal bool WaitingForSync => ReconnectPanel.Visibility == Visibility.Visible;
    internal void ShowReconnect(string title)
    {
        ReconnectTitle.Text = title;
        if (WaitingForSync) return;
        Suspend();
        Viewport.Visibility = Visibility.Hidden;
        ReconnectPanel.Visibility = Visibility.Visible;
        _timer.Start(); // Only the monotonic expiry check runs while the lesson is suspended.
    }
    public void Suspend()
    {
        _paused = true;
        _reminderGeneration++;
        _timer.Stop();
        _clockTimer.Stop();
        _displayClock.Reset();
        CloseReader(false);
        SetReaderBookmark(null);
        if (_overviewPreparation is not null) DiscardPendingHomework();
        _pager.Advance(false);
        CancelHold();
        _timeline.Suspend();
        CloseSeatingView();
        DismissNotice();
        SetEdge("None");
        _audio.Stop();
    }
    public void Stop() { Suspend(); ClearSeating(); _audio.Dispose(); }
    private void Render()
    {
        if (_paused || _timeline.State is not { } state) return;
        bool fresh = _timeline.Fresh;
        RenderConnection(state, _timeline.HasFreshStatus);
        bool manual=state.Manual is not null;
        ClassTitle.Text=manual?"手动自习":"学校自习";
        EndButton.Visibility=manual?Visibility.Visible:Visibility.Collapsed;EndButton.IsEnabled=fresh && state.Phase=="Active" && !_busy;
        SeatingButton.Visibility = SeatingStatus.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        int? idleSeconds = manual ? state.Manual!.HideSeconds : StudyIdleReturn.DefaultSeconds;
        bool scheduledPreparation = StudyPresentationTiming.ScheduledPreparation(state);
        HoldHint.Text = scheduledPreparation ? "长按 2 秒 · 开始时返回" : idleSeconds switch
        {
            null => "长按 2 秒 · 不自动返回",
            int seconds when seconds % 60 == 0 => $"长按 2 秒 · 闲置 {seconds / 60} 分钟返回",
            int seconds => $"长按 2 秒 · 闲置 {seconds} 秒返回"
        };
        HoldButton.ToolTip = scheduledPreparation ? "自习开始时自动返回，也可以从屏边提前返回。" :
            manual && state.Phase == "Preparing" ? "收起展示不会取消预约。到点后按原安排开始。" :
            manual && state.Manual!.HideSeconds is null ? "临时收起后不自动返回；后台监测与照片策略继续。" :
            "临时收起后，当前 Windows 会话连续无操作达到设定时长才返回；操作其他软件也会重新计时。后台监测与照片策略继续。";
        if (!_clockTimer.IsEnabled || !fresh) RenderClock();
        PhaseText.SetResourceReference(TextBlock.ForegroundProperty, fresh ? "StudyMint" : "StudyStatusMuted");
        PhaseText.Text = !fresh
            ? (manual ? "本机状态待同步" : state.PolicyState == "UNAVAILABLE" ? "自习安排待同步" : "学校时间待同步")
            : state.Phase switch { "Preparing" => "准备开始", "Active" => "自习进行中", "Ended" => "本次自习结束", _ => "自习暂停" };
        WindowText.Text = state.Window is { } w ? $"{w.Start:HH:mm} – {w.End:HH:mm}" : "—";
        if (state.Manual is { HasPlannedEnd: false } && state.Window is { } manualWindow)
            WindowText.Text = $"{manualWindow.Start:HH:mm} – 主动结束";
        SessionNote.Text = _returnError ?? (state.Display?.StageAudioError is not null ? "阶段提示音暂不可用" :
            state.Reason == "OFFLINE_CONTINUING" ? "按原安排结束" :
            state.Manual is { HasPlannedEnd: false } ? "最多采集 3 小时 · 学校定时自习优先" :
            manual ? "学校定时自习优先" : "");
        SessionNote.Visibility = SessionNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        bool capturing = fresh && state.Phase == "Active" && state.Execution is { Owner: "Schedule" or "Manual", State: "Active", SignalFresh: true } execution &&
            _noise is { State: "Active" } noise && (execution.Owner=="Schedule" || manual) && execution.SessionId == noise.SessionId &&
            (noise.Quality == "DigitalSilence" || noise.Quality is "Good" or "Clipping" && noise.CurrentDbfs is { } level && double.IsFinite(level));
        NoiseStatus.Text = !fresh ? "监测状态待确认" : manual && state.Phase == "Preparing" ? "尚未开始采集" :
            state.Execution?.Owner == "Manual" ? (capturing ? "正在监测" : "当前为手动监测") :
            StudySchedulePresentation.JournalProblem(state) ?? (capturing ? "正在监测" :
            state.Settings?.Noise.Enabled == false ? "噪音监测未启用" :
            state.Execution?.Reason == "MICROPHONE_NOT_CONFIGURED" ? "尚未选择麦克风" :
            state.Execution?.Reason == "MICROPHONE_DISCONNECTED" ? "麦克风已断开 · 等待重连" :
            state.CaptureState switch { "STARTING" or "WAITING_FRESH_SIGNAL" or "ACTIVE" => "正在等待采样", "STOPPING" => "正在停止监测", "STOPPED" => "监测已停止", "FAULTED" => "监测暂不可用", _ => "尚未开始采集" });
        NoiseStatus.SetResourceReference(TextBlock.ForegroundProperty, capturing ? "StudyMint" : "StudyStatusMuted");
        bool estimated = state.Settings?.Noise.Estimated is not null;
        var calibrationLabel = NoiseCalibrationPresentation.Describe(_calibration, _noise, fresh);
        CalibrationText.Text = calibrationLabel.Text;
        CalibrationBadge.ToolTip = calibrationLabel.Detail;
        CalibrationText.SetResourceReference(TextBlock.ForegroundProperty, calibrationLabel.Tone switch { "Normal" => "StudyMint", "Warning" => "StudySyncWarningText", _ => "StudyStatusMuted" });
        bool waitingForReference = fresh && _calibration is { State: "Saved", Method: "ManualReference" or "UsbReferenceBeta" } &&
            (_noise?.Estimate is null || state.Phase == "Preparing" && _noise.Estimate.State == "Stopped");
        NoiseDetail.Text = estimated ? waitingForReference ? "估算 dB(A) · 等待输入核对" :
            NoiseSignalPresentation.EstimateReason(_noise?.Estimate) : "dBFS · 数字信号电平";
        string mode = state.Settings?.Presentation.NoiseDisplay ?? "StatusTrend";
        TrendCanvas.Visibility = capturing && mode == "StatusTrend" ? Visibility.Visible : Visibility.Collapsed;
        Dbfs.Visibility = mode == "StatusDbfs" ? Visibility.Visible : Visibility.Collapsed;
        Dbfs.Text = estimated ? NoiseSignalPresentation.Estimated(capturing ? _noise?.Estimate?.CurrentDbA : null) :
            capturing ? NoiseSignalPresentation.Level(_noise!.CurrentDbfs) + " dBFS" : "— dBFS";
        DrawTrend(capturing && mode == "StatusTrend" && (!estimated || _noise?.Estimate?.State == "Active"), estimated);
        bool matchingThreshold = capturing && (!estimated || _noise?.Estimate?.State == "Active") && state.Threshold is { } threshold && threshold.SessionId == _noise!.SessionId;
        bool reminderUnavailable = matchingThreshold && state.Threshold!.ReminderError is not null;
        if (reminderUnavailable) NoiseDetail.Text += " · 纪律提醒暂不可用";
        NoiseDetail.ToolTip = estimated ? "估算 dB(A) 使用本机参考与 A 加权 F/S 统计。参考失效时暂停该单位的阈值判定；dBFS 采样继续。" : "dBFS 是数字信号电平，不能直接当作教室声压级。";
        if (estimated && _noise?.ReferenceNote is {} referenceNote) NoiseDetail.ToolTip += "\n"+referenceNote;
        SetEdge(matchingThreshold ? state.Threshold!.Band : "None");
        if (!capturing || estimated && _noise?.Estimate?.State != "Active") _timeline.CancelDiscipline();
        if (_shownNotice == "Discipline" && _timeline.Notice != "Discipline") _audio.Stop();
        // The reader temporarily disables the whole overview. Do not copy an inherited disabled state.
        HoldButton.IsEnabled = fresh && StudyPresentationTiming.CanHideDisplay(state) && !_busy;
        ManageButton.IsEnabled = fresh && StudyPresentationTiming.CanManageDisplay(state) && !_busy;
        if (!HoldButton.IsEnabled) CancelHold();
        var notice = _timeline.Notice;
        if (notice != _shownNotice)
        {
            if (notice is null) DismissNotice(); else PresentNotice(notice);
        }
        if (_timeline.TakeCue() is { } cue && fresh) _ = PlayReminderAsync(cue, state);
        if (matchingThreshold && _timeline.Notice is null && state.Threshold is { Band: "High", DisciplineId: { } id, ReminderError: null } && _disciplineAttempts.Add(id))
        {
            _disciplineOrder.Enqueue(id); if (_disciplineOrder.Count > 128) _disciplineAttempts.Remove(_disciplineOrder.Dequeue());
            _ = PlayDisciplineAsync(state, id);
        }
        if (!fresh) _audio.Stop();
        RenderAutomaticSeating(); RenderSeating();
        RenderHomework(state, fresh);
        OpenBanjianButton.IsEnabled = OpenBanjian is not null && CanOpenBanjian;
        _renderedAt = fresh ? _time.GetTimestamp() : null;
    }
    // This timer only paints text. It never renews the presentation heartbeat or drives a cue.
    private readonly DispatcherTimer _clockTimer = new(DispatcherPriority.Normal);
    private readonly StudyDisplayClock _displayClock;

    private bool? _clockSynced;
    private void RenderClock()
    {
        if (_paused || _timeline.State is not { } state) return;
        var reading = _displayClock.Read();
        bool local = state.Manual is not null || state.ClockSource == "Windows";
        bool legacy = !local && state.ClockSample is null;
        bool synced = _timeline.Fresh && reading.Now.HasValue;
        var now = synced ? reading.Now : legacy ? state.SchoolNow : null;
        string source = local ? "Windows 本机时间" : "ClassIsland 学校时间";
        string text = now?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "--:--:--";
        if (Clock.Text != text) Clock.Text = text;
        if (NoticeTime.Text != text) NoticeTime.Text = text;
        if (_clockSynced != synced)
        {
            _clockSynced = synced;
            Clock.SetResourceReference(TextBlock.ForegroundProperty, synced ? "StudyText" : "StudyStatusMuted");
        }
        DateSource.Text = now is { } date ? $"{date.ToString("M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN"))} · {source}" : "等待" + source;

        bool elapsed = state.Manual is { HasPlannedEnd: false };
        RemainingLabel.Text = elapsed ? "已进行" : "剩余时间";
        string remaining = "—";
        if (synced && state.Phase == "Active" && state.Window is { } window && now is { } current)
        {
            if (!elapsed && current >= window.End && state.SchoolNow < window.End)
                RemainingLabel.Text = "等待结束确认";
            else
            {
                double seconds = elapsed ? Math.Floor((current - window.Start).TotalSeconds)
                    : Math.Ceiling((window.End - current).TotalSeconds);
                remaining = TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss");
            }
        }
        if (Remaining.Text != remaining) Remaining.Text = remaining;
        RenderProgress(state, synced ? now : null);
        if (!synced) _clockTimer.Stop();
        else if (!_clockTimer.IsEnabled && reading.NextTick is { } delay)
        {
            _clockTimer.Interval = delay;
            _clockTimer.Start();
        }
    }
    private void RenderConnection(StudyHostState state, bool fresh)
    {
        var label = StudyConnectionPresentation.Describe(state, _connection, fresh);
        SyncText.Text = label.Text; SchoolSync.ToolTip = label.Detail;
        SyncDot.SetResourceReference(Shape.FillProperty, label.Tone switch { "Normal" => "StudySyncNormal", "Warning" => "StudySyncWarning", _ => "StudySyncMuted" });
        SeatingConnection.SetResourceReference(TextBlock.ForegroundProperty, label.Tone == "Warning" ? "StudySeatingWarningText" : "StudySeatingStatusText");
        SyncText.SetResourceReference(TextBlock.ForegroundProperty, label.Tone switch { "Normal" => "StudyStatusMuted", "Warning" => "StudySyncWarningText", _ => "StudySyncMutedText" });
    }
    private void RenderProgress(StudyHostState state, DateTimeOffset? displayTime)
    {
        if (state.Window is not { } window || window.End <= window.Start || state.Manual is { HasPlannedEnd: false })
        {
            _progressWindow = null; _progressStep = -1;
            ProgressInfo.Visibility = ProgressTrack.Visibility = ProgressFill.Visibility = Visibility.Collapsed;
            ProgressPercent.Text = "";
            return;
        }
        if (_progressWindow != window)
        {
            _progressWindow = window; _progressStep = -1;
            ProgressFill.Visibility = Visibility.Collapsed;
        }
        bool fresh = displayTime.HasValue;
        ProgressInfo.Visibility = ProgressTrack.Visibility = Visibility.Visible;
        ProgressCaption.Text = fresh ? "时间进度" : "时间待同步 · 上次进度";
        ProgressInfo.ToolTip = fresh ? "本次自习的时间进度" : "时间待同步，保留最近一次确认的进度";
        ProgressInfo.Opacity = ProgressFill.Opacity = fresh ? 1 : .6;
        if (displayTime is { } now)
        {
            // Keep visual progress in step with the countdown. Only a confirmed end may fill the outline.
            double fraction = (now - window.Start).TotalSeconds / (window.End - window.Start).TotalSeconds;
            int step = (int)Math.Floor(Math.Clamp(fraction, 0, 1) * 10000);
            if (state.SchoolNow < window.End) step = Math.Min(step, 9999);
            if (step != _progressStep)
            {
                _progressStep = step;
                var bounds = ProgressTrack.Data.Bounds;
                double perimeter = 2 * (bounds.Width + bounds.Height - 4 * 18) + 2 * Math.PI * 18;
                var dashes = new DoubleCollection { perimeter * step / 10000 / ProgressFill.StrokeThickness, perimeter / ProgressFill.StrokeThickness };
                dashes.Freeze();
                ProgressFill.StrokeDashArray = step == 10000 ? null : dashes;
                ProgressFill.Visibility = step == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        ProgressPercent.Text = _progressStep >= 0 ? $"{_progressStep / 100}%" : "—";
    }
    private void DrawTrend(bool capturing, bool estimated)
    {
        if (capturing && ReferenceEquals(_drawnNoise, _noise) && _drawnEstimated == estimated) return;
        _drawnEstimated = estimated;
        _drawnNoise = capturing ? _noise : null;
        TrendCanvas.Children.Clear();
        if (!capturing || _noise?.Summary is not { } summary) return;
        double end = Math.Max(60, summary.ElapsedSeconds), start = end - 60, prior = -10;
        Polyline? line = null;
        foreach (var point in estimated ? (_noise.EstimatedTrend ?? []).Select(p => (p.Seconds, Level: p.DbA, p.Quality)) :
            _noise.Trend.Select(p => (p.Seconds, Level: p.Dbfs, p.Quality)))
        {
            if (point.Seconds < start) continue;
            if (point.Level is not { } level || !double.IsFinite(level) || point.Quality == "Invalid") { line = null; continue; }
            if (line is null || point.Seconds - prior > 1)
            {
                line = new() { StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round };
                line.SetResourceReference(Shape.StrokeProperty, "StudyMint");
                TrendCanvas.Children.Add(line);
            }
            double y = estimated ? (130 - Math.Clamp(level, 30, 130)) / 100 * 48 : -Math.Clamp(level, -100, 0) / 100 * 48;
            line.Points.Add(new((point.Seconds - start) / 60 * 360, y)); prior = point.Seconds;
        }
    }
    private async Task PlayReminderAsync(string cue, StudyHostState state)
    {
        int generation = _reminderGeneration;
        if (_reminderPermission is not null && !await _reminderPermission(cue, state)) return;
        if (!_paused && generation == _reminderGeneration && _timeline.Fresh && _timeline.Notice == cue && _timeline.State is { } current &&
            current.Version == state.Version && current.Window == state.Window && current.Display?.InstanceId == state.Display?.InstanceId)
            _audio.Play(cue);
    }
    private async Task PlayDisciplineAsync(StudyHostState state, Guid id)
    {
        int generation = _reminderGeneration;
        // Formal StudyWindow always supplies the Host permission check. An unconnected preview is silent.
        if (_reminderPermission is null || !await _reminderPermission("Discipline", state)) return;
        if (_paused || generation != _reminderGeneration || !_timeline.Fresh || _timeline.State is not { } current ||
            current.Version != state.Version || current.Window != state.Window || current.Display?.InstanceId != state.Display?.InstanceId ||
            current.Threshold?.DisciplineId != id || current.Threshold.SessionId != _noise?.SessionId ||
            current.Settings?.Noise.Estimated is not null && _noise?.Estimate?.State != "Active" ||
            _noise is not { State: "Active", Quality: "Good" or "Clipping" } || !_timeline.BeginDiscipline()) return;
        PresentNotice("Discipline"); _audio.Play("Discipline");
        // The five-second overlay pauses homework just like the other stage notices.
        RenderHomework(current, true);
    }
    private void SetEdge(string band)
    {
        if (band is not ("Medium" or "High")) band = "None";
        if (_edgeBand == band) return;
        _edgeBand = band;
        ThresholdText.Text = band switch { "High" => "高线以上", "Medium" => "中线以上", _ => "" };
        ThresholdText.SetResourceReference(TextBlock.ForegroundProperty, band == "High" ? "StudyHighBand" : "StudyMediumBand");
        ThresholdBadge.SetResourceReference(Border.BackgroundProperty, band == "High" ? "StudyHighBackground" : "StudyMediumBackground");
        ThresholdBadge.Visibility = band == "None" ? Visibility.Collapsed : Visibility.Visible;
        if (band != "None")
            foreach (var edge in NoiseEdge.Children.OfType<Rectangle>())
                edge.SetResourceReference(Shape.FillProperty, band == "High" ? "StudyHighEdge" : "StudyMediumEdge");
        NoiseEdge.BeginAnimation(OpacityProperty, null);
        NoiseEdge.Visibility = band == "None" ? Visibility.Collapsed : Visibility.Visible;
        NoiseEdge.Opacity = band == "High" ? .85 : .36;
        // Four static gradients, one short entrance; no fullscreen blur, looping animation or frame buffer.
        if (band != "None") NoiseEdge.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, NoiseEdge.Opacity, TimeSpan.FromMilliseconds(260)) { FillBehavior = FillBehavior.Stop });
    }
    private void PresentNotice(string kind)
    {
        DismissNotice(); _shownNotice = kind; int generation = _animationGeneration;
        NoticeTitle.Text = kind switch { "Preparing" => "准备开始", "Active" => "自习开始", "Discipline" => "注意纪律", _ => "自习结束" };
        StageNotice.SetResourceReference(Border.BackgroundProperty, kind switch
        {
            "Preparing" => "StudyPreparing", "Active" => "StudyActive",
            "Discipline" => "StudyDiscipline", _ => "StudyNotice"
        });
        StageNotice.Visibility = Visibility.Visible;
        var intro = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { FillBehavior = FillBehavior.Stop };
        intro.Completed += (_, _) => { if (generation == _animationGeneration) { NoticeCopy.BeginAnimation(OpacityProperty, null); NoticeCopy.Opacity = 1; } };
        NoticeCopy.Opacity = 1; NoticeCopy.BeginAnimation(OpacityProperty, intro);
        // Blur is restricted to the text glyphs in XAML. No fullscreen blur or permanent pulse timer.
    }
    private void DismissNotice()
    { _animationGeneration++; _shownNotice = null; StageNotice.Visibility = Visibility.Collapsed; NoticeCopy.BeginAnimation(OpacityProperty, null); }
    private async Task EndStudyAsync()
    {
        if (_end is null || _busy || !_timeline.Fresh || _timeline.State is not { Phase: "Active", Manual.SessionId: not null }) return;
        _busy = true; Render();
        try { await _end(); }
        finally { _busy = false; if (!_paused) Render(); }
    }
    public Task HideAsync() => TryHideAsync();

    private async Task<bool> TryHideAsync()
    {
        if (WaitingForSync) return await _hide();
        if (_busy || _paused || !_timeline.Fresh || !StudyPresentationTiming.CanHideDisplay(_timeline.State)) return false;
        _busy = true; HoldButton.IsEnabled = ManageButton.IsEnabled = false;
        try { return await _hide(); }
        finally { _busy = false; if (!_paused) Render(); }
    }
    public void ReturnError(string? message) { _returnError = message; if (!_paused) Render(); }
    private async void ManageClicked(object sender, RoutedEventArgs e)
    { if (ManageButton.IsEnabled && !WaitingForSync && await TryHideAsync() && _paused) _manage(); }
}
