using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class NoiseReferenceWindow : Window
{
    private sealed record Choice(string Id, string Name);
    private sealed record SampleRow(Guid Id, string Description);
    private NoiseProtectionState? _access;
    private NoiseProtectionState? _verifiedAccess;
    internal void UseVerifiedAccess(NoiseProtectionState state)
    {
        _verifiedAccess = state;
        ReferenceCredentials.Visibility = Visibility.Collapsed;
        VerifiedCredentialHint.Visibility = Visibility.Visible;
        UpdateRefreshLabel();
    }
    private void RestoreCredentials(bool clear)
    {
        _verifiedAccess = null;
        ReferenceCredentials.Visibility = Visibility.Visible;
        VerifiedCredentialHint.Visibility = Visibility.Collapsed;
        if (clear) ManagementSecret.Clear();
        UpdateRefreshLabel();
    }
    private async Task ReadAccessAsync(CancellationToken token, long stamp)
    {
        var reply = await HostClient.RequestAsync(_pipe, "noise.management.status", token);
        if (!_order.Current(stamp) || _lifetime.IsCancellationRequested || (_manualWorkspace && !_manualVisible)) return;
        ShowAccess(reply.NoiseProtection);
    }
    private void ShowAccess(NoiseProtectionState? state)
    {
        if (_manualWorkspace && _access is { } previous && state is { } current &&
            (previous.ManagementSource != current.ManagementSource || previous.CredentialRevision != current.CredentialRevision ||
             previous.InstanceId != current.InstanceId))
            ManagementSecret.Clear();
        if (_verifiedAccess is { } verified && (state?.ManagementSource != verified.ManagementSource ||
            state?.CredentialRevision != verified.CredentialRevision || state?.InstanceId != verified.InstanceId))
            RestoreCredentials(true);
        _access = state;
        ManagementLabel.Text = CalibrationAccess.Label(_access); ManagementHint.Text = CalibrationAccess.Hint(_access);
        UpdateButtons();
    }
    private readonly CalibrationUiOrder _order = new();
    private long _activeRead;
    private readonly string _pipe;
    private readonly string? _meterPath;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private NoiseReferenceState? _state;
    private Guid? _ownedSampleDraft;
    private long? _ownedSamplingRevision;
    private bool _busy, _reading, _connected, _closing, _allowClose, _verifying;
    private TaskCompletionSource? _pendingUsbStart;
    private Guid? _autoFieldDraft;
    internal bool HasActiveSample => _pendingUsbStart is not null || _autoFieldDraft is not null || _state?.State == "Sampling";
    private long? _autoPrimaryRevision;
    private bool _autoCheckQueued, _autoCheckStarted, _renderingPreferences;
    private int _step = 1;
    private int _displayedStep;
    private string SelectedWorkflow => _meterPath is null ? "Stable" : WorkflowChoice.SelectedValue as string ?? "Classroom";
    private static readonly Choice[] UsbModes = [new("Classroom", "教室现场校准（Beta）"), new("Stable", "严格校准 · 稳定声场")];
    public NoiseReferenceWindow(string pipe, string? meterPath = null)
    {
        _pipe = pipe; _meterPath = meterPath; InitializeComponent(); DesktopDialogSizing.Attach(this, pipe);
        ManagementSecret.PasswordChanged += (_, _) =>
        {
            using var password = ManagementSecret.SecurePassword;
            _hasRefreshSecret = password.Length > 0;
            UpdateRefreshLabel();
        };
        ReferenceSampleLayout.Children.Remove(ReferenceSampleReading);
        LegacySampleDetailsBody.Children.Add(ReferenceSampleReading);
        OptionalRangeInputs.IsExpanded = true;
        OptionalRangeInputs.Template = (ControlTemplate)ReferenceRoot.FindResource("ManualFlatExpanderTemplate");
        ManualReferenceInputs.Orientation = Orientation.Horizontal;
        if (meterPath is not null)
        {
            Title = "USB 声级计校准 (Beta) · NPEduTools"; Heading.Text = "USB 声级计校准 (Beta)";
            StepNavigation.Visibility = Visibility.Visible;
            BeginDraft.Content = "下一步：准备采样";
            SampleDetails.IsExpanded = false;
            WorkflowNote.Text = "声级计和麦克风按本机时间同期采样，无法确认硬件精确同步。结果仅供估算，不代表标准 LAeq。更换设备或调整输入设置后需重新校准。";
        }
        else AdvancedSettings.IsExpanded = true;
        WorkflowChoice.ItemsSource = UsbModes;
        WorkflowOptions.Visibility = meterPath is not null ? Visibility.Visible : Visibility.Collapsed;
        WorkflowChoice.SelectedValue = meterPath is not null ? "Classroom" : "Stable";
        TimeMode.ItemsSource = new[] { new Choice("Slow", "SLOW · 慢响应"), new Choice("Fast", "FAST · 快响应") };
        ReferenceInstructions.Text = ManualReferenceInstructions;
        TimeMode.SelectedIndex = 0;
        RoleChoice.ItemsSource = new[] { new Choice("Primary", "第一电平"), new Choice("Check", "复核电平") };
        RoleChoice.SelectedIndex = 0;
        _timer.Tick += async (_, _) => await ReadAsync();
        Loaded += async (_, _) => { if (!_manualWorkspace) { _timer.Start(); await ReadAsync(); } };
        Closed += (_, _) => { _timer.Stop(); _order.Advance(); _lifetime.Cancel(); _usbWorkspaceChanged = null; ManagementSecret.Clear(); };
        Closing += async (_, e) =>
        {
            _autoFieldDraft = null;
            bool OwnsSample() => _state is { State: "Sampling", Draft.MeterDevicePath: not null } &&
                _ownedSampleDraft == _state.Draft.Id && _ownedSamplingRevision == _state.Revision;
            if (_allowClose || !_closing && _pendingUsbStart is null && !OwnsSample()) return;
            e.Cancel = true; if (_closing) return; _closing = true;
            _timer.Stop(); UpdateButtons();
            // A separate deadline permits cancellation even if a status poll is stalled.
            try
            {
                // Keep the start transport alive until its bounded response settles. Only its
                // Accepted receipt can establish ownership; never infer ownership from a poll.
                if (_pendingUsbStart is { } pending) await pending.Task.WaitAsync(TimeSpan.FromSeconds(4));
                _autoFieldDraft = null;
                if (!OwnsSample() || _state is not { Draft: { } currentDraft } current) return;
                var command = new NoiseReferenceCommand("cancel", current.InstanceId, current.Revision,
                    ManagementSecret.Password, currentDraft.Id);
                using var deadline = new CancellationTokenSource(3500);
                await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), "noise.reference.command", NoiseReference: command), deadline.Token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException) { }
            finally { _allowClose = true; Close(); } // Host's per-segment 20/40 s limit is independent of this window.
        };
        UpdateButtons();
    }
    private Task ReadAsync() => ReadCoreAsync(false);
    private Task ReadCoreAsync(bool force)
    {
        if ((!force && (_reading || _busy)) || _closing || _lifetime.IsCancellationRequested ||
            (_manualWorkspace && !_manualVisible)) return Task.CompletedTask;
        return ReadStatusAsync(_order.Advance());
    }

    private async Task ReadStatusAsync(long stamp)
    {
        _activeRead = stamp; _reading = true;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(3500);
            await ReadAccessAsync(deadline.Token, stamp);
            if (!_order.Current(stamp) || _lifetime.IsCancellationRequested || (_manualWorkspace && !_manualVisible)) return;
            var reply = await HostClient.RequestAsync(_pipe, "noise.reference.status", deadline.Token);
            if (!_order.Current(stamp) || _lifetime.IsCancellationRequested || (_manualWorkspace && !_manualVisible)) return;
            _connected = reply.Outcome == "Succeeded" && reply.NoiseReference is not null;
            if (_connected) Render(reply.NoiseReference!);
            else { _autoFieldDraft = null; OperationMessage.Text = CalibrationAccess.Message(reply.ErrorCode, reply.Message, _access); }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { if (_order.Current(stamp) && !_lifetime.IsCancellationRequested) { _autoFieldDraft=null; _connected = false; OperationMessage.Text = _manualWorkspace
                ? "后台连接不可用。重新连接后会核对原草稿和采样段。" : "后台连接不可用；已停止自动续采，请刷新，旧状态不能用于保存。"; } }
        finally { if (_activeRead == stamp) _reading = false; UpdateButtons(); }
    }
    private static string Number(double? value) => value?.ToString("F2", CultureInfo.CurrentCulture) ?? "—";
    private static string Role(string role) => role == "Primary" ? "第一电平" : "复核电平";
    private const string ManualReferenceInstructions = "看 DLY-2202 屏幕中央的 SPL 大数字，右侧须为 A，并与草稿 FAST／SLOW 一致、关闭 MAX 保持。这里没有单独的‘稳定读数’模式：填入本段同期采样期间持续小幅波动的代表读数，范围 30–130 dB(A)；明显起伏时请重采，不要只抄结束瞬间或把最低／最高取中点。最低／最高可成对填写，仅检查波动，本流程不称为 LAeq。";
    private static string Quality(string value) => value switch
    { "Good" => "采样有效", "Interrupted" => "已中断，须重采", "Clipping" => "削波，须重采", "Incomplete" => "采样不足，须重采", _ => "信号异常，须重采" };
    private static bool MatchesClassroomResult(NoiseReferenceDraft draft, NoiseReferenceEvaluation incoming)
    {
        var expected = NoiseReferenceCalibration.Evaluate(draft);
        return expected.Ready && incoming.Assessment == expected.Assessment &&
            incoming.OffsetDb == expected.OffsetDb && incoming.CheckErrorDb == expected.CheckErrorDb;
    }

    internal void Render(NoiseReferenceState state)
    {
        // Reject incomplete nested data before caching it: selection events and
        // UpdateButtons also read _state after a failed render.
        var incomingEvaluation = state.Evaluation;
        if (incomingEvaluation is null || state.Draft is { } incomingDraft &&
            (incomingDraft.Samples is null || incomingDraft.Samples.Any(sample => sample is null)) ||
            incomingEvaluation.Ready && (incomingEvaluation.OffsetDb is not { } candidateOffset || !double.IsFinite(candidateOffset) ||
                incomingEvaluation.CheckErrorDb is not { } candidateError || !double.IsFinite(candidateError) ||
                state.Draft is { Workflow: "Classroom" } classroomDraft &&
                !MatchesClassroomResult(classroomDraft, incomingEvaluation)))
            throw new InvalidDataException("参考校准状态格式不兼容，请刷新或更新后台。");
        bool finishedSample = _state?.State == "Sampling" && state.State != "Sampling";
        var previous = _state;
        bool changed = previous?.Revision != state.Revision || previous.InstanceId != state.InstanceId ||
            InUsbWorkspace && previous.DeviceId != state.DeviceId;
        bool newDraft = InUsbWorkspace ? CurrentUsbDraft(previous)?.Id != CurrentUsbDraft(state)?.Id :
            previous?.Draft?.Id != state.Draft?.Id;
        if (changed && !_busy && !_verifying) OperationMessage.Text = "";
        var previousSelected = (SampleList.SelectedItem as SampleRow)?.Id;
        ObserveUsbInterruption(previous, state);
        _state = state;
        bool usb = state.Draft?.MeterDevicePath is not null || _meterPath is not null;
        var shownDraft = InUsbWorkspace ? CurrentUsbDraft(state) : state.Draft;
        bool field = NoiseReferenceContract.IsAutomaticPair(shownDraft?.Workflow);
        if (InUsbWorkspace) RenderLiveReadings(state, shownDraft);
        if (changed) AcceptReferenceWarning.IsChecked=false;
        UsbReviewWarningSurface.Visibility = AcceptReferenceWarning.Visibility =
            state.Evaluation.Assessment?.WarningRequired == true && (!InUsbWorkspace || shownDraft is not null)
            ? Visibility.Visible : Visibility.Collapsed;
        SamplingHeading.Text = _manualWorkspace ? "本段采样与同期读数" :
            field ? InUsbWorkspace ? "现场校准" : "2　自动采集两段现场统计" :
            usb ? InUsbWorkspace ? "同期采样" : "2　采样与自动取得同期读数" : "2　采样与填入同期读数";
        ManualReferenceInputs.Visibility = SameWindow.Visibility = AttachReference.Visibility = usb ? Visibility.Collapsed : Visibility.Visible;
        ReferenceInstructions.Text = usb ? "同期读数由 USB 自动取得，不能手动覆盖；预热、跨窗口、迟到和不完整数据不用于参考。模式、MAX、低电量、量程变化或断线会使本段作废。" :
            ManualReferenceInstructions;
        DeviceStatus.Text = state.DeviceId is null ? "请先保存监测麦克风" : state.DeviceName is { } name ? "监测麦克风：" + name : "监测麦克风已选择";
        if (_manualWorkspace) DeviceStatus.ToolTip = DeviceStatus.Text;
        ReferenceHealth.Text = state.Error is not null || state.InvalidationReason is not null ? "参考不可用 · 请重新校准；原配置保留" :
            state.Profile is null ? "尚未保存估算参考" : state.FreshSignatureMatched ? "已保存估算参考 · 本次输入已核对" : "已保存估算参考 · 正式采样时核对输入设置";
        ReferenceHealth.ToolTip = state.Error ?? state.InvalidationReason;
        ProfileStatus.Text = state.Error is not null && state.Profile is null ? "校准不可用 · 原文件保留" : state.Profile is not { } p ? "未参考校准 · 尚无已确认的外部参考配置" :
            $"{(state.Error is not null ? "校准不可用" : state.InvalidationReason is not null ? "校准已失效" : NoiseCalibrationPresentation.MethodName(p.Method))} · {p.Instrument} · A/{p.TimeWeighting} · 偏移 {p.OffsetDb:+0.00;-0.00;0.00} dB\n" +
            (NoiseReferenceCalibration.Describe(p) is {} note?note+"\n":"") +
            (state.Error is not null || state.InvalidationReason is not null ? "参考不可用：" + (state.Error ?? state.InvalidationReason) + "；请新建草稿重新校准。" : "正式监测会核对所选设备、输入设置与格式；匹配后另行显示估算 dB(A)，原始 dBFS 保留。");
        DraftStatus.Text = shownDraft is { Workflow: "Classroom" } room
            ? $"当前记录：{room.Instrument} · A/{room.TimeWeighting.ToUpperInvariant()} · 已采 {room.Samples.Count(s => s.Quality == "Good")} / 2 段"
            : shownDraft is { } d ? $"当前草稿：{d.Instrument} · A/{d.TimeWeighting} · 波动 ≤ {d.StabilityDb:F1} dB · " +
            (field?$"自动通过 ≤ {d.CheckToleranceDb:F1} dB，复核硬上限 5 dB":$"复核差值 ≤ {d.CheckToleranceDb:F1} dB") : "请先明确检查门槛并新建草稿。";
        if (InUsbWorkspace && shownDraft is null && state.Draft is not null)
            DraftStatus.Text = "已有其他仪表或麦克风的草稿。继续准备时需明确确认替换，已保存的参考保留。";
        if (newDraft && shownDraft is { } draft && (!_manualWorkspace || ManualDraft(state) is not null))
        {
            _renderingPreferences=true;
            // Keep an existing v2 draft resumable without offering it for new classroom sessions.
            WorkflowChoice.ItemsSource = draft.Workflow == "Field"
                ? UsbModes.Append(new Choice("Field", "旧版现场校准")).ToArray() : UsbModes;
            WorkflowChoice.SelectedValue = draft.Workflow;
            Instrument.Text = draft.Instrument; TimeMode.SelectedValue = draft.TimeWeighting;
            Stability.Text = draft.StabilityDb.ToString(CultureInfo.CurrentCulture);
            CheckTolerance.Text = draft.CheckToleranceDb.ToString(CultureInfo.CurrentCulture);
            _renderingPreferences=false;
        }
        UpdateWorkflowInstructions(SelectedWorkflow);
        Progress.Maximum = NoiseReferenceCalibration.Duration(state.Draft?.Workflow??SelectedWorkflow);
        Progress.Value = state.MeasuredSeconds;
        MeterStatus.Text = state.Meter?.Reading is { } reading ?
            $"USB {reading.Decibels:F1} dB(A) · {reading.TimeWeighting} · 往返 {reading.RoundTripMilliseconds:F0} ms · 读数年龄 {state.Meter.AgeSeconds:F2} 秒\n{state.Meter.Message}" : state.Meter?.Message ??
            (usb ? "USB 仅在明确开始本段采样时连接，到时／取消后释放；不会自动重连。" : "");
        SamplingStatus.Text = state.State == "Sampling" ? (field ? state.Draft!.Samples.Any(s => s.Role == "Primary") ? "第二段复核 · " : "第一段参考 · " : "") + $"预热／采样中 · 已采有效统计 {state.MeasuredSeconds:F1} / {Progress.Maximum:g} 秒 · 总过程 {state.ProgressSeconds:F1} / 最多 {NoiseReferenceCalibration.CaptureLimit(state.Draft?.Workflow??"Stable"):g} 秒。" +
            (_manualWorkspace ? "返回后本段仍可完成，到时自动释放设备。" : "关闭此窗口不会无限占用设备，到时自动释放。") :
            state.State == "Busy" ? "当前采集占用或运行保护生效（准备／自习／考试、暂停或状态未确认），暂不可操作参考校准。" :
            state.State == "Unsupported" ? "当前后台尚不支持 A 加权参考采样，请更新后台。" : state.CaptureMessage ??
            (usb ? "重采同一电平会替换上次的采样数据和读数。" : "请选择电平开始采样；重采同一电平会替换其旧统计和参考读数。");
        if (InUsbWorkspace) RenderUsbSamplingStatus(state, shownDraft);
        if (_manualWorkspace) RenderManualSegments(previous, state, changed);
        else if (changed)
        {
            var samples = shownDraft?.Samples ?? [];
            SampleList.ItemsSource = samples.Select(s => new SampleRow(s.Id,
                $"{(field?s.Role=="Primary"?"第一段":"复核段":Role(s.Role))} · {Quality(s.Quality)} · {s.WindowStartedAt.ToLocalTime():HH:mm:ss}–{s.WindowEndedAt.ToLocalTime():HH:mm:ss}\n" +
                $"A 加权数字统计 {Number(s.DigitalDbfs)} dBFS · 波动 {Number(s.MaximumDbfs - s.MinimumDbfs)} dB · 覆盖 {s.Coverage:P0} · 削波 {s.ClippedPercent:F2}% · 参考 {Number(s.ReferenceDbA)} dB(A)" +
                (s.MeterEvidence is { } evidence ? $"\nUSB (Beta) · {evidence.Readings} 次 · 连续跨度 {evidence.SpanSeconds:F2} 秒 · 最大间隔 {evidence.MaximumGapSeconds:F2} 秒" : ""))).ToArray();
            SampleList.SelectedItem = ((IEnumerable<SampleRow>)SampleList.ItemsSource).FirstOrDefault(s => s.Id == previousSelected);
            if (SampleList.SelectedItem is null && samples.Count > 0) SampleList.SelectedIndex = samples.Count - 1;
            if (samples.Count == 1) RoleChoice.SelectedValue = samples[0].Role == "Primary" ? "Check" : "Primary";
        }
        var evaluation = state.Evaluation;
        bool classroomResult = shownDraft?.Workflow == "Classroom" && evaluation.Ready;
        if (!classroomResult)
            EvaluationStatus.Text = evaluation.Message + (evaluation.OffsetDb is { } offset ?
                $"\n候选偏移 {offset:+0.00;-0.00;0.00} dB · {(field?"第二段偏移复核差值":"第二电平复核差值")} {Number(evaluation.CheckErrorDb)} dB" : "");
        ClassroomOffset.Visibility = classroomResult && !InUsbWorkspace ? Visibility.Visible : Visibility.Collapsed;
        if (classroomResult && !InUsbWorkspace)
        {
            var first = shownDraft!.Samples.Single(s => s.Role == "Primary");
            var second = shownDraft.Samples.Single(s => s.Role == "Check");
            ClassroomOffset.Text = $"建议修正值　{evaluation.OffsetDb:+0.00;-0.00;0.00} dB";
            EvaluationStatus.Text = $"声级计　{first.ReferenceDbA:F1} / {second.ReferenceDbA:F1} dB(A)　　麦克风　{first.DigitalDbfs:F1} / {second.DigitalDbfs:F1} dBFS\n" +
                $"两段修正值相差 {Math.Abs(evaluation.CheckErrorDb!.Value):F2} dB。{evaluation.Message}";
        }
        if (InUsbWorkspace)
        {
            if (changed) ResultDetails.IsExpanded = false;
            RenderUsbComparison(state, shownDraft);
        }
        if (InUsbWorkspace && shownDraft is null) EvaluationStatus.Text = "当前仪表暂无可复核的同期采样。";
        if (state.Error is not null) OperationMessage.Text = "外部参考文件不可用，原文件已保留；未应用任何新值。";
        if (!_manualWorkspace && _meterPath is not null)
        {
            if (state.Draft?.MeterDevicePath != _meterPath || InUsbWorkspace && shownDraft is null) _step = 1;
            else if (state.State == "Sampling") _step = 2;
            else if (newDraft) _step = state.Evaluation.Ready ? 3 : 2;
            else if (finishedSample && (state.Evaluation.Ready || state.Draft.Samples.Any(s => s.Role == "Check" || s.Quality != "Good")))
                _step = InUsbWorkspace && _usbNeedsMeterCheck ? 2 : 3;
        }
        ContinueFieldSequence(state);
        UpdateButtons();
    }
    private void UpdateWorkflowInstructions(string workflow)
    {
        bool field = NoiseReferenceContract.IsAutomaticPair(workflow);
        if (_meterPath is not null)
        {
            bool classroom = workflow == "Classroom";
            AdvancedSettings.Visibility = classroom ? Visibility.Collapsed : Visibility.Visible;
            ClassroomGuide.Visibility = classroom ? Visibility.Visible : Visibility.Collapsed;
            DraftStatus.Visibility = classroom && _state?.Draft is null ? Visibility.Collapsed : Visibility.Visible;
            BeginDraft.Content = classroom ? _state?.Draft is null ? "开始教室校准" : "重新校准…" : "准备同期采样";
            ConfirmProfile.Content = workflow == "Classroom" ? "保存并应用" : "确认并保存估算参考";
            if (InUsbWorkspace)
            {
                SyncUsbChoices();
                ClassroomGuide.Text = "自动采集两段，每段 30 秒。两段加上预热共约 70 秒。无需刻意保持安静。";
                if (classroom && _state?.Draft is null) BeginDraft.Content = "开始校准";
            }
        }
        ToleranceLabel.Text=field?"自动通过差值（dB）":"复核允许差值（dB）";
        LimitInstructions.Text=_manualWorkspace ? "允许波动和复核允许差值均填 0.1–5 dB。修改门槛须新建草稿。" :
            field ? "现场模式：允许声场波动 0.1–20 dB，默认 20；自动通过差值 0.1–3 dB，默认 3。超过自动门槛但不超过 5 dB 需明确确认，超过 5 dB 不能保存。这些是工程门槛，不是精度保证。修改后须新建草稿。" :
            "严格模式：允许波动与复核差值均为 0.1–5 dB，须明确填写。两段参考至少相差 6 dB；这些不是设备精度。修改后须新建草稿。";
        if (_meterPath is not null)
        {
            SamplingInstructions.Text = field
                ? "保持声级计和麦克风的位置、设置不变，无需刻意改变音量。采完两段后请核对并保存。"
                : "依次采集「第一电平」和「复核电平」。每段音量要稳定，两段读数至少相差 6 dB。";
            SamplingDetailsText.Visibility = Visibility.Visible;
            SamplingDetailsText.Text = field
                ? "每段采样 30 秒，两段加上预热共约 70 秒。第一段有效后自动采第二段。采样失败、取消、断线或退出会停止续采。结果不会自动保存。"
                : "每段先预热 5 秒，再采集约 10 秒，最长 20 秒。6 dB 的间隔用于检查输入链路，不能代表设备精度。";
        }
        else
        {
            SamplingInstructions.Text = _manualWorkspace
                ? $"仪表 A/{(_state?.Draft?.TimeWeighting == "Fast" ? "FAST" : "SLOW")}。两段同期读数至少相差 6 dB。"
                : "先采第一电平，再换一个稳定电平作复核。两段参考至少相差 6 dB；此间隔用于检查输入链路，不是精度承诺。每次先预热 5 秒，再收集约 10 秒统计，总过程最多 20 秒。";
        }
        RoleChoice.Visibility=field?Visibility.Collapsed:Visibility.Visible;
        StartSample.Content = workflow == "Classroom" ? "开始第 1 段" : field ? "开始现场校准（两段自动）" : "开始本段采样";
    }
    private void WorkflowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Stability is null || _renderingPreferences) return;
        _autoFieldDraft=null;
        Stability.Text=SelectedWorkflow=="Field"?"20":"";
        CheckTolerance.Text=SelectedWorkflow=="Field"?"3":"";
        if (SelectedWorkflow == "Stable") AdvancedSettings.IsExpanded = true;
        UpdateWorkflowInstructions(SelectedWorkflow);UpdateButtons();
    }
    private void WarningSelected(object sender,RoutedEventArgs e)=>UpdateButtons();
    private void ContinueFieldSequence(NoiseReferenceState state)
    {
        if (_autoFieldDraft is not {} owned) return;
        if (state.Draft is not { } draft || !NoiseReferenceContract.IsAutomaticPair(draft.Workflow) || draft.Id!=owned || state.Error is not null || state.State is "Busy" or "Unsupported")
        { _autoFieldDraft=null; return; }
        if (!_autoCheckStarted && (state.State=="Sampling" ? state.Revision!=_autoPrimaryRevision :
            state.State=="Ready" && state.Revision!=_autoPrimaryRevision+1)) {_autoFieldDraft=null;return;}
        if (state.State!="Ready") return;
        if (draft.Samples.Any(s=>s.Quality!="Good") || draft.Samples.Any(s=>s.Role=="Check")) {_autoFieldDraft=null;return;}
        if (draft.Samples.SingleOrDefault(s=>s.Role=="Primary") is not {} first || _autoCheckQueued || _busy) return;
        if (!NoiseReferenceContract.MeterEvidenceValid(first.MeterEvidence, draft.Workflow) || first.SameWindowConfirmed!=true) {_autoFieldDraft=null;return;}
        if (draft.Workflow == "Field" && (first.MaximumDbfs-first.MinimumDbfs>draft.StabilityDb ||
            first.ReferenceMaximumDbA-first.ReferenceMinimumDbA>draft.StabilityDb))
        { _autoFieldDraft=null;OperationMessage.Text="第一段声场波动超过本草稿允许值，自动续采已停止；可调整门槛并新建草稿，原确认参考保留。";return; }
        _autoCheckQueued=true;
        Dispatcher.BeginInvoke(new Action(async()=> {
            if (_lifetime.IsCancellationRequested || !WorkspacePanel.Visible(this) || _autoFieldDraft!=owned || _autoPrimaryRevision is not {} revision ||
                _state is not {} current || !OwnsFieldContinuation(current,owned,revision,first.Id))
            { _autoFieldDraft=null;return; }
            await SendAsync("start", role: "Check", confirmedState: current);
        }));
    }
    internal static bool OwnsFieldContinuation(NoiseReferenceState state,Guid draft,long primaryRevision,Guid sample) =>
        primaryRevision>=0 && primaryRevision<long.MaxValue && state.State=="Ready" && state.Revision==primaryRevision+1 && state.Error is null &&
        state.Draft is { } d && NoiseReferenceContract.IsAutomaticPair(d.Workflow) && d.Id==draft && d.Samples.Count==1 && d.Samples[0].Id==sample && d.Samples[0].Role=="Primary";
    private void UpdateButtons()
    {
        if (BeginDraft is null) return;
        bool idle = !_busy && !_closing && _connected && _state is { State: "Ready", Error: null };
        RefreshStatus.IsEnabled = !_busy && !_closing && !_verifying && !_lifetime.IsCancellationRequested;
        ConfigureManagement.IsEnabled = !_busy && !_closing && !_verifying && _access?.ManagementSource != "School";
        bool draft = idle && _state!.Draft is not null;
        bool matchingDraft = draft && _state!.Draft!.MeterDevicePath == _meterPath && _state.Draft.Workflow==SelectedWorkflow;
        if (InUsbWorkspace) matchingDraft &= CurrentUsbDraft(_state) is not null && !_usbNeedsMeterCheck;
        WorkflowChoice.IsEnabled = idle && _autoFieldDraft is null;
        if (_meterPath is not null) TimeMode.IsEnabled = WorkflowChoice.IsEnabled;
        BeginDraft.IsEnabled = idle && _state!.DeviceId is not null;
        StartSample.IsEnabled = matchingDraft && (!InUsbWorkspace || _autoFieldDraft is null);
        CancelSample.IsEnabled = !_busy && !_closing && _connected && _state is { State: "Sampling" } &&
            (!InUsbWorkspace || _ownedSampleDraft == CurrentUsbDraft(_state)?.Id && _ownedSamplingRevision == _state.Revision);
        RemoveSample.IsEnabled = matchingDraft && SampleList.SelectedItem is SampleRow;
        AttachReference.IsEnabled = RemoveSample.IsEnabled && _state!.Draft!.MeterDevicePath is null;
        ConfirmProfile.IsEnabled = matchingDraft && _state!.Evaluation.Ready && (_state.Evaluation.Assessment?.WarningRequired!=true || AcceptReferenceWarning.IsChecked==true);
        ClearProfile.IsEnabled = idle && _state!.Profile is { } profile &&
            (!InUsbWorkspace || profile.MeterDevicePath == _meterPath && profile.DeviceId == _state.DeviceId);
        if (!_connected)
        {
            ReferenceHealth.Text = "后台连接待确认 · 旧状态不能用于保存";
            ReferenceHealth.ToolTip = null;
            ProfileStatus.Text = "校准状态待确认 · 旧信息不能证明当前已应用";
            SamplingStatus.Text = "暂时无法确认采样是否停止。请刷新状态。";
            ClassroomOffset.Visibility = Visibility.Collapsed;
            EvaluationStatus.Text = "请刷新状态后再核对结果。";
            UsbReviewWarningSurface.Visibility = AcceptReferenceWarning.Visibility = Visibility.Collapsed;
            if (AcceptReferenceWarning.IsChecked == true) AcceptReferenceWarning.IsChecked = false;
            MeterStatus.Text = "仪表读数待确认 · 不沿用旧 USB 读数";
        }
        UpdateSteps();
        UpdateRefreshLabel();
        if (InUsbWorkspace) UpdateUsbActions();
        ReferenceReview.Revalidate();
        _usbWorkspaceChanged?.Invoke();
    }
    private void UpdateSteps()
    {
        if (_manualWorkspace) { UpdateManualSteps(); return; }
        if (_meterPath is null) return; // Keep the standalone manual entry and its controls available.
        PreparePanel.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        SamplePanel.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (_displayedStep != _step) { _displayedStep = _step; ReferencePageScroll.ScrollToTop(); }
        bool navigating = _connected && !_busy && !_closing && !_verifying && _state?.State != "Sampling" && _autoFieldDraft is null;
        SetupStep.IsEnabled = !_busy && !_closing && !_verifying && (!_connected || navigating);
        SamplingStep.IsEnabled = ReviewSamples.IsEnabled = navigating && _state?.Draft?.MeterDevicePath == _meterPath;
        ResultStep.IsEnabled = navigating && _state?.Draft?.MeterDevicePath == _meterPath && _state?.Draft?.Samples.Count is > 0;
        SetupStep.Tag = _step == 1 ? "active" : null;
        SamplingStep.Tag = _step == 2 ? "active" : null;
        ResultStep.Tag = _step == 3 ? "active" : null;
    }
    private void Navigate(int step)
    {
        if (_manualWorkspace)
        {
            if (step == 1 && SetupStep.IsEnabled ||
                step == 2 && SamplingStep.IsEnabled ||
                step == 3 && ResultStep.IsEnabled)
            { _step = step; UpdateButtons(); }
            return;
        }
        if (_busy || _closing || _verifying || _connected && (_state?.State == "Sampling" || _autoFieldDraft is not null)) return;
        if (!_connected && step != 1) return;
        if (step != 1 && (_state?.Draft?.MeterDevicePath != _meterPath || InUsbWorkspace && CurrentUsbDraft(_state) is null)) return;
        if (step == 1 && SelectedWorkflow == "Field") WorkflowChoice.SelectedValue = "Classroom";
        _step = step; UpdateButtons(); ReferencePageScroll.ScrollToTop();
    }
    private void SetupClicked(object sender, RoutedEventArgs e) => Navigate(1);
    private void SamplingClicked(object sender, RoutedEventArgs e) => Navigate(2);
    private void ResultClicked(object sender, RoutedEventArgs e) => Navigate(3);
    private async Task SendAsync(string action, string? role = null, Guid? sample = null,
        double? reference = null, double? minimum = null, double? maximum = null, NoiseReferenceState? confirmedState = null)
    {
        if (_busy || _closing || _verifying || _state is null || _lifetime.IsCancellationRequested ||
            (_manualWorkspace && (!_manualVisible || !_connected || (action is not ("begin" or "clear") && ManualDraft(_state) is null))))
            return;
        if (InUsbWorkspace && (!_connected || _usbNeedsMeterCheck ||
            action is not ("begin" or "clear") && CurrentUsbDraft(_state) is null ||
            action == "cancel" && (_ownedSampleDraft != CurrentUsbDraft(_state)?.Id || _ownedSamplingRevision != _state.Revision))) return;
        if (InUsbWorkspace && !NoiseManagementContract.SecretValid(ManagementSecret.Password))
        {
            RestoreCredentials(false);
            _step = 1;
            OperationMessage.Text = "请先输入当前管理口令。原草稿和采样记录保留。";
            UpdateButtons();
            ManagementSecret.Focus();
            return;
        }
        double? stability = null, tolerance = null;
        if (action == "begin" && SelectedWorkflow != "Classroom")
        {
            if (!double.TryParse(Stability.Text, out double s) || !double.TryParse(CheckTolerance.Text, out double t) ||
                !NoiseReferenceContract.StabilityLimit(s,SelectedWorkflow) || !NoiseReferenceContract.CheckLimit(t,SelectedWorkflow))
            { OperationMessage.Text = SelectedWorkflow=="Field"?"现场模式允许波动为 0.1–20 dB，自动通过差值为 0.1–3 dB；不是精度承诺。":"请明确填写 0.1–5 dB 的允许波动与复核差值；它们不是精度承诺。"; return; }
            stability = s; tolerance = t;
        }
        var expected = confirmedState ?? _state;
        string instrument = Instrument.Text.Trim();
        if (SelectedWorkflow == "Classroom")
        {
            // The picker can append a disambiguating suffix to identical device names.
            instrument = _usbWorkspaceMeter?.Name.Trim() ?? "DLY-2202";
            if (instrument.Length > 80) instrument = instrument[..64] + "…" + instrument[^15..];
            if (!NoiseReferenceContract.InstrumentValid(instrument)) instrument = "DLY-2202";
        }
        var command = new NoiseReferenceCommand(action, expected.InstanceId, expected.Revision, ManagementSecret.Password,
            action is "begin" or "clear" ? null : expected.Draft?.Id,
            action == "begin" ? instrument : null, action == "begin" ? TimeMode.SelectedValue as string : null,
            stability, tolerance, role, sample, reference, minimum, maximum, action == "reference" && SameWindow.IsChecked == true,
            action == "begin" ? _meterPath : null, action=="begin"?SelectedWorkflow:null,
            action=="confirm" && AcceptReferenceWarning.IsChecked==true);
        if (!NoiseReferenceContract.Valid(command)) { OperationMessage.Text = "请检查口令、草稿和输入值，并确认参考读数的时段与仪表设置。"; return; }
        NoiseReferenceState? prepared = null;
        long stamp = _order.Advance(); _busy = true; UpdateButtons();
        TaskCompletionSource? pendingStart = action == "start" && _meterPath is not null ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        if (pendingStart is not null) _pendingUsbStart = pendingStart;
        if (action is "begin" or "cancel" or "remove" or "clear") _autoFieldDraft=null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(3500);
            var reply = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), "noise.reference.command", NoiseReference: command), deadline.Token);
            if (!_order.Current(stamp) || _lifetime.IsCancellationRequested) return;
            _connected = reply.NoiseReference is not null && (!_manualWorkspace || _manualVisible);
            if (reply.NoiseProtection is not null) ShowAccess(reply.NoiseProtection);
            if (action == "start" && reply.Outcome == "Accepted" && reply.NoiseReference is { State: "Sampling", Draft: { } owned } started)
            { _ownedSampleDraft = owned.Id; _ownedSamplingRevision = started.Revision;
              if (!_closing && NoiseReferenceContract.IsAutomaticPair(owned.Workflow) && role=="Primary") {_autoFieldDraft=owned.Id;_autoPrimaryRevision=started.Revision;_autoCheckQueued=false;_autoCheckStarted=false;}
              if (NoiseReferenceContract.IsAutomaticPair(owned.Workflow) && role=="Check") _autoCheckStarted=true;
            }
            else if(action=="start") _autoFieldDraft=null;
            if (action == "cancel" && reply.Outcome == "Succeeded")
            { _ownedSampleDraft = null; _ownedSamplingRevision = null; }
            if (reply.NoiseReference is { } state) Render(state);
            if (command is { Action: "begin", Workflow: "Classroom" } && reply.Outcome == "Succeeded" &&
                reply.NoiseReference is { State: "Ready", Error: null, Draft: { Workflow: "Classroom", Samples.Count: 0 } created } ready &&
                ready.InstanceId == expected.InstanceId && ready.Revision == expected.Revision + 1 &&
                created.Id != expected.Draft?.Id && created.DeviceId == expected.DeviceId && ready.DeviceId == expected.DeviceId &&
                created.Instrument == command.Instrument && created.MeterDevicePath == command.MeterDevicePath && created.TimeWeighting == command.TimeWeighting)
                prepared = ready;
            if (InUsbWorkspace && reply.ErrorCode is "MANAGEMENT_SECRET_INVALID" or "MANAGEMENT_NOT_CONFIGURED")
            {
                RestoreCredentials(true);
                _step = 1;
                UpdateButtons();
            }
            if (_manualWorkspace && reply.Outcome == "Succeeded")
            {
                if (action == "begin" && ManualDraft(_state) is not null) _step = 2;
                if (action == "reference" && ManualReviewReady(ManualDraft(_state))) _step = 3;
            }
            OperationMessage.Text = InUsbWorkspace && reply.Outcome is ("Accepted" or "Succeeded") && action is ("begin" or "start" or "confirm")
                ? "" : CalibrationAccess.Message(reply.ErrorCode, reply.Message, _access);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { if (_order.Current(stamp) && !_lifetime.IsCancellationRequested) { _autoFieldDraft=null; _connected = false; OperationMessage.Text = _manualWorkspace
                ? "操作结果未确认。正在核对原草稿，不会自动重复采样或保存。"
                : "操作结果未确认，已停止自动续采；请刷新核对，不会自动重复采样或保存。"; } }
        finally
        {
            _busy = false;
            if (ReferenceEquals(_pendingUsbStart, pendingStart)) _pendingUsbStart = null;
            pendingStart?.TrySetResult();
            UpdateButtons();
        }
        // Only this click's successful begin receipt can start capture. A poll or reconnect never can.
        if (prepared is not null && ReferenceEquals(prepared, _state) && _order.Current(stamp) && _connected &&
            !_closing && !_lifetime.IsCancellationRequested && WorkspacePanel.Visible(this) &&
            SelectedWorkflow == "Classroom" && StartSample.IsEnabled && ManagementSecret.Password == command.Secret)
            await SendAsync("start", role: "Primary", confirmedState: prepared);
    }
    private void SampleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_manualWorkspace) { ManualSampleSelected(); return; }
        var sample = _state?.Draft?.Samples.FirstOrDefault(s => s.Id == (SampleList.SelectedItem as SampleRow)?.Id);
        ReferenceValue.Text = sample?.ReferenceDbA?.ToString(CultureInfo.CurrentCulture) ?? "";
        ReferenceMinimum.Text = sample?.ReferenceMinimumDbA?.ToString(CultureInfo.CurrentCulture) ?? "";
        ReferenceMaximum.Text = sample?.ReferenceMaximumDbA?.ToString(CultureInfo.CurrentCulture) ?? "";
        SameWindow.IsChecked = sample?.SameWindowConfirmed == true; UpdateButtons();
    }
    // Step 2/3 hide the entire setup panel, even if its password box still holds a value.
    private bool _hasRefreshSecret;
    private bool VerifyOnRefresh => _step == 1 && ReferenceCredentials.Visibility == Visibility.Visible && _hasRefreshSecret;

    private void UpdateRefreshLabel() =>
        RefreshStatus.Content = VerifyOnRefresh ? "验证口令并刷新" : "刷新状态";

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing || _verifying || _lifetime.IsCancellationRequested) return;
        if (!VerifyOnRefresh)
        { await ReadCoreAsync(true); return; }
        if (_manualWorkspace && !_manualVisible) return;
        string secret = ManagementSecret.Password;
        long stamp = _order.Advance();
        bool Current() => _order.Current(stamp) && !_closing && !_lifetime.IsCancellationRequested &&
            (!_manualWorkspace || _manualVisible) && secret == ManagementSecret.Password;
        _busy = _verifying = true;
        try
        {
            UpdateButtons();
            await ReadStatusAsync(stamp);
            if (!Current()) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(3500);
            var reply = await CalibrationAccess.VerifyAsync(_pipe, secret, deadline.Token);
            if (!Current()) return;
            ShowAccess(reply.NoiseProtection ?? _access);
            OperationMessage.Text = reply.Outcome == "Succeeded" ? _connected ? "管理口令验证通过，校准状态已刷新。" : "管理口令验证通过。校准状态待确认，请稍后刷新。" :
                CalibrationAccess.Message(reply.ErrorCode, reply.Message, _access);
            if (reply.Outcome != "Succeeded") RestoreCredentials(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { if (Current()) OperationMessage.Text = "未能确认口令，请检查后台连接后重试。"; }
        finally { _busy = _verifying = false; UpdateButtons(); }
    }
    private async void ManagementClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing || _verifying || _lifetime.IsCancellationRequested) return;
        _busy = true; _order.Advance(); UpdateButtons();
        try { if (await ManagementEditor.EditAsync(_pipe, ReferencePageScroll, ConfigureManagement)) RestoreCredentials(true); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { _autoFieldDraft = null; _connected = false; OperationMessage.Text = "无法读取后台管理设置，请检查后台连接后重试；未修改口令。"; return; }
        finally { _busy = false; UpdateButtons(); }
        if (_lifetime.IsCancellationRequested || !WorkspacePanel.Visible(this)) return;
        await ReadCoreAsync(true); UpdateButtons();
    }
    private void ReviewReference(Button source, NoiseReferenceState snapshot, WorkspaceReview.Copy copy, string action, string? role = null)
    {
        var authority = CalibrationAccess.Identity(_access);
        var step = _step;
        var workflow = SelectedWorkflow;
        bool Current() => source.IsEnabled && _connected && !_verifying && !_lifetime.IsCancellationRequested &&
            _step == step && SelectedWorkflow == workflow && authority == CalibrationAccess.Identity(_access) &&
            _state is { } current && current.InstanceId == snapshot.InstanceId && current.Revision == snapshot.Revision &&
            current.DeviceId == snapshot.DeviceId && current.Draft?.Id == snapshot.Draft?.Id &&
            current.Draft?.MeterDevicePath == snapshot.Draft?.MeterDevicePath &&
            (role is null || role == SamplingRole());
        ReferenceReview.Open(source, ReferencePageScroll, copy, Current,
            () => OperationMessage.Text = "参考校准状态已变化，本次操作未提交，请重新确认。",
            () => SendAsync(action, role: role, confirmedState: snapshot));
    }

    private async void BeginClicked(object sender, RoutedEventArgs e)
    {
        if (!BeginDraft.IsEnabled || _state is not { } state) return;
        bool otherSource = _manualWorkspace && ManualDraft(state) is null || InUsbWorkspace && CurrentUsbDraft(state) is null;
        if (state.Draft is not { } draft || draft.Samples.Count == 0 && !otherSource)
        {
            await SendAsync("begin", confirmedState: state);
            return;
        }
        string origin = draft.MeterDevicePath != _meterPath
            ? draft.MeterDevicePath is null ? "手动参考草稿" : _meterPath is null ? "USB 参考草稿" : "另一台声级计的草稿"
            : draft.DeviceId != state.DeviceId ? "其他麦克风的草稿" : "原参考草稿";
        ReviewReference(BeginDraft, state, new("新建参考草稿", $"{origin} · {draft.Samples.Count} 段采样",
            SelectedWorkflow == "Classroom" ? "替换后立即开始两段采样，含预热约 70 秒。" :
            _meterPath is null ? "新草稿使用手动填写的同期读数。" : $"新草稿使用当前 USB 声级计 · {_usbWorkspaceMeter?.Name ?? Instrument.Text}",
            "原草稿的采样统计和同期读数会被替换。已保存的参考配置保留。", SelectedWorkflow == "Classroom" ? "替换并开始" : "替换草稿"), "begin");
    }

    private string? SamplingRole() => NoiseReferenceContract.IsAutomaticPair(SelectedWorkflow)
        ? InUsbWorkspace && CanResumeUsbCheck(_state) ? "Check" : "Primary"
        : RoleChoice.SelectedValue as string;

    private async void StartClicked(object sender, RoutedEventArgs e)
    {
        if (!StartSample.IsEnabled || _state is not { } snapshot || InUsbWorkspace && _autoFieldDraft is not null) return;
        var role = SamplingRole();
        if (InUsbWorkspace && role == "Primary" && NoiseReferenceContract.IsAutomaticPair(SelectedWorkflow) && CurrentUsbDraft(snapshot)?.Samples.Count > 0)
        {
            ReviewNewPair(StartSample, snapshot);
            return;
        }
        if (_manualWorkspace && ManualDraft(snapshot)?.Samples.FirstOrDefault(sample => sample.Role == role) is { } previous)
        {
            string level = role == "Check" ? "复核电平" : "第一电平";
            bool edited = _manualInputSample?.Id == previous.Id && CaptureManualReading(previous) != SavedReading(previous);
            string reading = edited ? "此段有未保存的修改，重新采样后需要重新填写读数。" :
                previous.ReferenceDbA is { } value ? $"已记录的同期读数　{value:g} dB(A)" : "此段尚未保存同期读数。";
            ReviewReference(StartSample, snapshot, new("重新采样", level, reading,
                "此电平的采样统计和同期读数将被替换。其他采样段和已保存的参考配置保留。", "重新采样"), "start", role);
            return;
        }
        await SendAsync("start", role: role, confirmedState: snapshot);
    }
    private async void CancelClicked(object sender, RoutedEventArgs e) => await SendAsync("cancel");
    private async void RemoveClicked(object sender, RoutedEventArgs e) => await SendAsync("remove", sample: (SampleList.SelectedItem as SampleRow)?.Id);
    private async void ReferenceClicked(object sender, RoutedEventArgs e)
    {
        if (_manualWorkspace && (!AttachReference.IsEnabled || _manualInputSample?.Id != (SampleList.SelectedItem as SampleRow)?.Id))
            return;
        bool ParseOptional(string text, out double? value)
        { value = null; if (string.IsNullOrWhiteSpace(text)) return true; if (!double.TryParse(text, out double v)) return false; value = v; return true; }
        if (!double.TryParse(ReferenceValue.Text, out double reference) || !ParseOptional(ReferenceMinimum.Text, out var minimum) ||
            !ParseOptional(ReferenceMaximum.Text, out var maximum) || !NoiseReferenceContract.ReferenceRange(reference, minimum, maximum) || SameWindow.IsChecked != true)
        { OperationMessage.Text = "请填写 30–130 dB(A) 的同期参考值并勾选确认；最低／最高须成对且包含参考值。"; return; }
        await SendAsync("reference", sample: (SampleList.SelectedItem as SampleRow)?.Id, reference: reference, minimum: minimum, maximum: maximum);
    }
    private async void ConfirmClicked(object sender, RoutedEventArgs e) => await SendAsync("confirm");
    private async void ClearClicked(object sender, RoutedEventArgs e) => await SendAsync("clear");
}
