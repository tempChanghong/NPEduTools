using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class NoiseReferenceWindow
{
    private SoundMeterDevice? _usbWorkspaceMeter;
    private Action? _usbWorkspaceChanged;
    private bool _usbNeedsMeterCheck;
    private bool InUsbWorkspace => _usbWorkspaceMeter is not null;
    private bool CredentialsAreHidden() => ReferenceCredentials.Visibility == Visibility.Collapsed ||
        ManagementSecret.Password.Length == 0;

    internal void UseUsbWorkspace(SoundMeterDevice meter, Action changed)
    {
        _usbWorkspaceMeter = meter;
        _usbWorkspaceChanged = changed;
        ReferenceRoot.Tag = "UsbWorkspace";
        Heading.Visibility = DeviceStatus.Visibility = StepNavigation.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(ReferenceHeadingActions, Dock.Right);
        ReferenceRoot.VerticalAlignment = VerticalAlignment.Top;
        ReferenceRoot.MaxWidth = 960;
        ReferenceFooter.Background = System.Windows.Media.Brushes.Transparent;
        ReferenceFooter.BorderThickness = new Thickness(0);
        ReferenceFooterActions.HorizontalAlignment = HorizontalAlignment.Center;
        BeginDraft.MinWidth = 180;
        BeginDraft.MinHeight = ConfirmProfile.MinHeight = 46;
        PrepareTitle.Text = "准备采样";
        SetupHint.Text = "将声级计靠近麦克风，选择 A 加权，关闭 MAX。采样时保持位置不变。";
        VerifiedCredentialHint.Visibility = OriginalChoices.Visibility = Visibility.Collapsed;
        UsbOptions.Visibility = Visibility.Visible;
        TimeMode.SelectionChanged += (_, _) => SyncUsbChoices();
        SavedReference.Header = "已保存的校准与使用说明";
        RefreshStatus.Content = "刷新";
        RefreshStatus.Padding = new Thickness(8, 3, 8, 3);
        RefreshStatus.MinHeight = 40;
        UpdateWorkflowInstructions(SelectedWorkflow);
        UpdateButtons();
    }

    internal int UsbWorkspaceStep => _step == 3 ? 2 : 1;
    internal string UsbReturnStatus => !_connected ? "待核对" : _usbNeedsMeterCheck ? "需重连" :
        _pendingUsbStart is not null ? "启动中" : _state?.State == "Sampling" ? "采样中" :
        _autoFieldDraft is not null ? "待续采" : CanResumeUsbCheck(_state) ? "待采第 2 段" :
        CurrentUsbDraft(_state)?.Samples.Count > 0 ? "查看记录" : "采样设置";

    internal (Guid? Instance, Guid? Draft, long? Revision, string? State, bool Connected, bool Interrupted, bool Starting)
        UsbSamplingIdentity => (_state?.InstanceId, _state?.Draft?.Id, _state?.Revision, _state?.State,
            _connected, _usbNeedsMeterCheck, _pendingUsbStart is not null);

    internal bool UsbNeedsMeterCheck => _usbNeedsMeterCheck;
    internal bool CanChangeUsbMeter => !_busy && !_closing && !_verifying && !HasActiveSample;
    internal bool CanShowUsbPreparation => CanChangeUsbMeter && _step != 1 && !_usbNeedsMeterCheck;
    private bool CanNavigateUsbDraft => CanChangeUsbMeter && _connected && !_usbNeedsMeterCheck &&
        CurrentUsbDraft(_state)?.Workflow == SelectedWorkflow;
    internal bool CanShowUsbSampling => CanNavigateUsbDraft && _step != 2;
    internal bool CanShowUsbReview => CanNavigateUsbDraft && _step != 3 && CurrentUsbDraft(_state)?.Samples.Count > 0;

    internal void ShowUsbPreparation() { if (CanShowUsbPreparation) Navigate(1); }
    internal void ShowUsbSampling() { if (CanShowUsbSampling) Navigate(2); }
    internal void ShowUsbReview() { if (CanShowUsbReview) Navigate(3); }

    internal string UsbWorkspaceContext
    {
        get
        {
            if (_usbWorkspaceMeter is not { } meter) return "";
            string device = _state?.DeviceName ?? (_state is null ? "待核对" :
                _state.DeviceId is null ? "请先在自习设备设置中保存" : "已选定");
            string status = !_connected ? "连接待确认" :
                _usbNeedsMeterCheck ? "请重新查找声级计" : "";
            return $"声级计  {meter.Name}　　麦克风  {device}" + (status.Length > 0 ? $"　　{status}" : "");
        }
    }

    private NoiseReferenceDraft? CurrentUsbDraft(NoiseReferenceState? state) =>
        state?.Draft is { } draft && draft.MeterDevicePath == _meterPath && draft.DeviceId == state.DeviceId ? draft : null;

    private static bool UsableFieldSegment(NoiseReferenceSample sample, string role, string workflow) =>
        sample.Role == role && sample.Quality == "Good" && sample.SameWindowConfirmed &&
        NoiseReferenceContract.MeterEvidenceValid(sample.MeterEvidence, workflow);

    private bool CanResumeUsbCheck(NoiseReferenceState? state) =>
        CurrentUsbDraft(state) is { } draft && NoiseReferenceContract.IsAutomaticPair(draft.Workflow) &&
        draft.Samples.Any(sample => UsableFieldSegment(sample, "Primary", draft.Workflow)) &&
        !draft.Samples.Any(sample => UsableFieldSegment(sample, "Check", draft.Workflow));

    private void RenderUsbSamplingStatus(NoiseReferenceState state, NoiseReferenceDraft? draft)
    {
        if (_usbNeedsMeterCheck)
        {
            SamplingInstructions.Text = "点「重新查找」，接回并选择原声级计。已完成的有效采样会保留。";
            SamplingStatus.Text = "未能完成本段采样。";
            return;
        }
        if (draft is null || !NoiseReferenceContract.IsAutomaticPair(draft.Workflow)) return;
        if (state.State == "Sampling")
        {
            SamplingStatus.Text = $"第 {(IsSecondSegment(state, draft) ? 2 : 1)} 段　已采集 {state.MeasuredSeconds:F1} / {Progress.Maximum:g} 秒";
        }
        if (state.State != "Ready") return;
        if (draft.Samples.Any(s => s.Quality != "Good"))
        {
            SamplingInstructions.Text = "请核对设备和输入设置后重试。";
            SamplingStatus.Text = CanResumeUsbCheck(state) ? "第 1 段已保留，第 2 段需要重采。" : "第 1 段未完成，请重新采集。";
            StartSample.Content = CanResumeUsbCheck(state) ? "继续第 2 段" : "重采两段…";
        }
        else if (CanResumeUsbCheck(state))
        {
            SamplingInstructions.Text = "请保持声级计、麦克风的位置和设置不变。";
            SamplingStatus.Text = "第 1 段已记录 · 第 2 段待采。";
            StartSample.Content = "继续第 2 段";
        }
        else if (draft.Samples.Any(sample => UsableFieldSegment(sample, "Check", draft.Workflow)))
        {
            SamplingInstructions.Text = "重新采集会替换本次的两段记录。";
            SamplingStatus.Text = "两段均已记录，可在「确认结果」中查看。";
            StartSample.Content = "重采两段…";
        }
        else
        {
            SamplingInstructions.Text = "两段各 30 秒，含预热共约 70 秒。保持声级计和麦克风的位置及设置不变。结果不会自动保存。";
            SamplingStatus.Text = "第 1 段待采 · 第一段有效后才自动开始第 2 段。";
        }
    }

    private void ObserveUsbInterruption(NoiseReferenceState? previous, NoiseReferenceState state)
    {
        if (!InUsbWorkspace || previous is null || state.State != "Ready" ||
            !(state.MeterInterrupted ?? (state.CaptureMessage?.Contains("USB", StringComparison.Ordinal) == true)) ||
            CurrentUsbDraft(state) is not { } draft ||
            CurrentUsbDraft(previous) is not { } old || old.Id != draft.Id) return;
        if (draft.Samples.Any(sample => sample.Quality != "Good" && !old.Samples.Any(prior => prior.Id == sample.Id)))
            _usbNeedsMeterCheck = true;
    }
}
