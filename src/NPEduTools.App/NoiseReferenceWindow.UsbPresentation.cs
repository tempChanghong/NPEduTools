using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class NoiseReferenceWindow
{
    private bool _syncingChoices, _comparisonSaved;
    private readonly LevelTrace _meterTrace = new(), _micTrace = new();
    private (Guid Host, Guid Draft, long Revision, bool Second)? _liveSegment;
    private double _lastElapsed;

    private void SyncUsbChoices()
    {
        _syncingChoices = true;
        try
        {
            ChooseLegacy.Visibility = WorkflowChoice.Items.Count > 2 ? Visibility.Visible : Visibility.Collapsed;
            ChooseClassroom.IsChecked = SelectedWorkflow == "Classroom";
            ChooseStable.IsChecked = SelectedWorkflow == "Stable";
            ChooseLegacy.IsChecked = SelectedWorkflow == "Field";
            ChooseSlow.IsChecked = TimeMode.SelectedValue is "Slow";
            ChooseFast.IsChecked = TimeMode.SelectedValue is "Fast";
        }
        finally { _syncingChoices = false; }
    }

    private void UsbOptionSelected(object sender, RoutedEventArgs e)
    {
        if (_syncingChoices || !InUsbWorkspace || sender is not RadioButton { Tag: string value }) return;
        var selector = value is "Slow" or "Fast" ? TimeMode : WorkflowChoice;
        if (selector.IsEnabled) selector.SelectedValue = value;
    }

    private static bool IsSecondSegment(NoiseReferenceState state, NoiseReferenceDraft draft) =>
        state.Meter?.SamplingRole is { } role ? role == "Check" :
            draft.Samples.Any(s => UsableFieldSegment(s, "Primary", draft.Workflow));

    private void ClearLiveReadings()
    {
        _liveSegment = null;
        _meterTrace.Clear();
        _micTrace.Clear();
        LiveMeter.Text = LiveMic.Text = TimeLeft.Text = "—";
        MeterTrend.Data = MicTrend.Data = null;
        UsbLive.Visibility = Visibility.Collapsed;
    }

    private void RenderLiveReadings(NoiseReferenceState state, NoiseReferenceDraft? draft)
    {
        if (state.State != "Sampling" || draft is null || _usbNeedsMeterCheck || state.Error is not null ||
            !NoiseReferenceContract.IsAutomaticPair(draft.Workflow))
        {
            ClearLiveReadings();
            return;
        }
        bool second = IsSecondSegment(state, draft);
        var key = (state.InstanceId, draft.Id, state.Revision, second);
        if (_liveSegment != key || state.ProgressSeconds < _lastElapsed) ClearLiveReadings();
        _lastElapsed = state.ProgressSeconds;
        _liveSegment = key;
        UsbLive.Visibility = Visibility.Visible;
        double elapsed = state.ProgressSeconds;
        double measured = Math.Clamp(state.MeasuredSeconds, 0, 30);
        bool warming = measured == 0;
        bool missing = state.Meter?.Reading is null || state.Meter.AgeSeconds is not (>= 0 and <= NoiseReferenceContract.UsbMaximumGapSeconds) ||
            (!warming && state.Meter is { SamplingRole: not null, DigitalDbfs: null });
        string phase = missing && elapsed > 2 ? "等待读数" : warming ? "预热中" : "采集中";
        LivePhase.Text = $"第 {(second ? 2 : 1)} 段 · {phase}";
        double remaining = (warming ? Math.Max(0, 5 - elapsed) : 0) + 30 - measured + (second ? 0 : 35);
        int seconds = (int)Math.Ceiling(remaining - 1e-8);
        TimeLeft.Text = missing && elapsed > 2 ? "—" : $"{seconds / 60:00}:{seconds % 60:00}";
        FirstProgress.Value = second ? 30 : measured;
        SecondProgress.Value = second ? measured : 0;
        double? meter = state.Meter is { Reading: { } reading, AgeSeconds: >= 0 and <= NoiseReferenceContract.UsbMaximumGapSeconds }
            && NoiseReferenceContract.Reading(reading.Decibels) ? reading.Decibels : null;
        double? mic = !warming && state.Meter?.DigitalDbfs is { } level && double.IsFinite(level) ? level : null;
        LiveMeter.Text = meter?.ToString("F1") ?? "—";
        LiveMic.Text = mic?.ToString("F1") ?? "—";
        MeterTrend.Data = _meterTrace.Draw(elapsed, meter, MeterTrend.ActualWidth);
        MicTrend.Data = _micTrace.Draw(elapsed, mic, MicTrend.ActualWidth);
    }

    // Each plot uses its own relative scale. Keep only on-screen observations, never join gaps.
    private sealed class LevelTrace
    {
        private readonly Queue<(double At, double Value)> _points = new();
        public void Clear() => _points.Clear();
        public Geometry? Draw(double now, double? level, double width)
        {
            if (level is null) { Clear(); return null; }
            while (_points.Count > 0 && (_points.Peek().At < now - 12 || _points.Count >= 48)) _points.Dequeue();
            _points.Enqueue((now, level.Value));
            if (_points.Count < 2 || width <= 2) return null;
            double max = _points.Max(p => p.Value), min = _points.Min(p => p.Value);
            double scale = 26 / Math.Max(12, max - min);
            var line = new StreamGeometry();
            using (var context = line.Open())
            {
                double previous = double.NegativeInfinity;
                foreach (var point in _points)
                {
                    var position = new Point(width - 1 - (width - 2) * (now - point.At) / 12,
                        16 - (point.Value - (min + max) / 2) * scale);
                    if (point.At - previous > 1.5) context.BeginFigure(position, false, false);
                    else context.LineTo(position, true, false);
                    previous = point.At;
                }
            }
            line.Freeze();
            return line;
        }
    }

    private void ClearComparison()
    {
        _comparisonSaved = false;
        ResultTechnical.Text = ResultMeter.Text = ResultEstimate.Text = ResultMeterSecond.Text = ResultEstimateSecond.Text = "";
        UsbComparison.Visibility = ResultDetails.Visibility = Visibility.Collapsed;
    }

    private void RenderUsbComparison(NoiseReferenceState state, NoiseReferenceDraft? draft)
    {
        if (!_connected || _usbNeedsMeterCheck || state.Error is not null || state.State == "Sampling" ||
            draft is not { Workflow: "Classroom" } || state.Evaluation is not { Ready: true, OffsetDb: { } offset,
                CheckErrorDb: { } difference, Assessment: { } assessment } result)
        {
            ResultHeading.Text = "校准结果";
            ClearComparison();
            if (state.Error is not null || _usbNeedsMeterCheck) EvaluationStatus.Text = "请检查设备连接和校准状态。";
            else if (draft is { Workflow: "Classroom" } && draft.Samples.FirstOrDefault(s => s.Quality != "Good") is { } failed)
            {
                ResultHeading.Text = "本段未完成";
                EvaluationStatus.Text = failed.Quality switch
                {
                    "Clipping" => "麦克风输入过强。请调低输入音量，重新校准。",
                    "Incomplete" => "有效读数不足。请检查 USB 连接后重采。",
                    "Interrupted" => "采集已中断。返回采样后可重试。",
                    _ => "麦克风信号无效。请检查麦克风和输入设置。"
                };
            }
            return;
        }

        var first = draft.Samples.Single(s => s.Role == "Primary");
        var second = draft.Samples.Single(s => s.Role == "Check");
        _comparisonSaved = state.Profile is { Workflow: "Classroom" } profile && profile.DeviceId == draft.DeviceId &&
            profile.MeterDevicePath == draft.MeterDevicePath && profile.Samples is { Count: 2 } &&
            profile.Samples.Any(s => s.Id == first.Id) && profile.Samples.Any(s => s.Id == second.Id);
        UsbComparison.Visibility = ResultDetails.Visibility = Visibility.Visible;
        ResultHeading.Text = _comparisonSaved ? state.InvalidationReason is null ? "校准结果已保存" : "已保存的校准已失效" :
            assessment.WarningRequired ? "请核对采样结果" : "采集完成";
        ResultMeter.Text = $"{first.ReferenceDbA:F1}";
        ResultMeterSecond.Text = $"{second.ReferenceDbA:F1}";
        ResultEstimate.Text = $"{first.DigitalDbfs + offset:F1}";
        ResultEstimateSecond.Text = $"{second.DigitalDbfs + offset:F1}";
        ResultTechnical.Text = $"建议修正值  {offset:+0.00;-0.00;0.00} dB\n" +
            $"麦克风  {first.DigitalDbfs:F1} / {second.DigitalDbfs:F1} dBFS\n" +
            $"采样覆盖率  {first.Coverage:P1} / {second.Coverage:P1}　USB 读数  {first.MeterEvidence?.Readings} / {second.MeterEvidence?.Readings} 次";
        EvaluationStatus.Text = $"两段修正值相差 {Math.Abs(difference):F2} dB。" +
            (assessment.WarningRequired || Math.Abs(difference) > 3 + 1e-8 ? result.Message : "");
        if (_comparisonSaved) UsbReviewWarningSurface.Visibility = AcceptReferenceWarning.Visibility = Visibility.Collapsed;
    }

    private void UpdateUsbActions()
    {
        if (!_connected)
        {
            ClearLiveReadings();
            ResultHeading.Text = "校准状态待确认";
            ClearComparison();
        }
        bool live = _liveSegment is not null;
        // Status refreshes twice a second. Retain the explicit action for recovery and verification.
        ReferenceHeadingActions.Visibility = _connected && _state?.Error is null && ReferenceCredentials.Visibility == Visibility.Collapsed
            ? Visibility.Collapsed : Visibility.Visible;
        ReferenceHealth.Visibility = _connected && _state is { Error: null, InvalidationReason: null, Profile: null }
            ? Visibility.Collapsed : Visibility.Visible;
        SamplingHeading.Visibility = SamplingInstructions.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        Progress.Visibility = live || !_connected || _usbNeedsMeterCheck || NoiseReferenceContract.IsAutomaticPair(SelectedWorkflow) ? Visibility.Collapsed : Visibility.Visible;
        SamplingStatus.TextAlignment = live ? TextAlignment.Center : TextAlignment.Left;
        bool running = _state?.State == "Sampling" || _autoFieldDraft is not null;
        bool ready = _connected && !_usbNeedsMeterCheck && _state?.Error is null;
        StartSample.Visibility = ready && _step == 2 && !running ? Visibility.Visible : Visibility.Collapsed;
        CancelSample.Visibility = _connected && _step == 2 && running ? Visibility.Visible : Visibility.Collapsed;
        bool comparison = _step == 3 && UsbComparison.Visibility == Visibility.Visible;
        RepeatClassroom.Visibility = comparison ? Visibility.Visible : Visibility.Collapsed;
        RepeatClassroom.IsEnabled = comparison && ready && !running && StartSample.IsEnabled;
        ReviewSamples.Visibility = ready && _step == 3 && !comparison ? Visibility.Visible : Visibility.Collapsed;
        ConfirmProfile.Visibility = ready && _step == 3 && _state?.Evaluation.Ready == true && !_comparisonSaved ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RepeatClassroomClicked(object sender, RoutedEventArgs e)
    {
        if (RepeatClassroom.IsEnabled && _state is { } state) ReviewNewPair(RepeatClassroom, state);
    }

    private void ReviewNewPair(Button source, NoiseReferenceState snapshot) =>
        ReviewReference(source, snapshot, new("重新采集两段", _usbWorkspaceMeter!.Name,
            "每段采集 30 秒，两段加上预热共约 70 秒。请保持声级计和麦克风位置不变。",
            "本次采样记录将被替换。已保存的校准结果保留。", "重采两段"), "start", "Primary");
}
