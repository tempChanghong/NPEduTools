using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class RecordingWindow : Window
{
    internal static RecordingOptions? ReadSavedOptions(string endpoint)
    {
        string path = StartupPreferencesStore.PathFor(endpoint).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        var current = RecordingPreferencesStore.Read(path);
        if (current.Damage is not null) throw new InvalidDataException("录课偏好文件已损坏。请在录制设置中恢复。");
        return current.Options;
    }
    private readonly RecordingClient _client;
    private readonly Func<Task<RecordingEnvironment>> _probe;
    private readonly string _endpoint;
    private readonly string _preferencesPath;
    private bool _shutdown, _probing, _viewReady, _editing, _probeWhenIdle;
    internal Action? WorkspaceReturn { get; init; }
    private Action? _returnToPlan;
    private string? _stateError;
    private string? _lastVisiblePhase;
    private string? _deviceSelectionError;
    private string? _probeError;
    private RecordingEnvironment? _environment;
    private RecordingOptions? _saved;
    // An editable form is never the source of defaults, even before the first successful probe.
    private RecordingOptions _defaultOptions = new("", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "NPEduTools"));
    private RecordingPreferencesStore.Snapshot? _preferences;
    private string? _preferenceProblem;
    private bool _confirmPreferenceRecovery;
    private bool _preparingStart;
    private bool _savingSettings;
    private long _startGeneration;
    internal RecordingWindow(RecordingClient client, string endpoint)
        : this(client, endpoint, RecordingClient.ProbeAsync) { }
    internal RecordingWindow(RecordingClient client, string endpoint, Func<Task<RecordingEnvironment>> probe)
    {
        _client = client;
        _probe = probe;
        _endpoint = endpoint;
        _preferencesPath = StartupPreferencesStore.PathFor(endpoint).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        InitializeComponent();
        var body = (FrameworkElement)Content;
        body.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false)
            {
                _startGeneration++;
                StartVerification.Cancel();
                _confirmPreferenceRecovery = false;
                UpdatePreferenceWarning();
            }
        };
        body.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !_confirmPreferenceRecovery) return;
            args.Handled = true;
            CancelRecoveryConfirmation();
        };
        OutputDirectory.TextChanged += (_, _) => FormChanged();
        DesktopDialogSizing.Attach(this, endpoint);
        ReadPreferences();
        ApplySavedOptions(_preferences?.Options);
        _client.Changed += Apply;
        Loaded += async (_, _) => { _viewReady = true; _probeWhenIdle = _client.State.Active; await ProbeAsync(); Apply(_client.State); };
        Closing += (_, e) => { if (!_shutdown) { e.Cancel = true; Hide(); } };
        Closed += (_, _) => _client.Changed -= Apply;
        Apply(_client.State);
    }
    public void Shutdown() { _shutdown = true; Close(); }
    private async Task ProbeAsync()
    {
        if (_probing || _client.State.Active) return;
        _probing = true;
        // Freeze the selection draft before awaiting enumeration so its result
        // cannot overwrite edits made while the device snapshot is in flight.
        Apply(_client.State);
        try
        {
            _environment = await _probe();
            // Settings may have been closed or reopened during the probe.
            PopulateDevices(_environment, DisplayChoice.SelectedValue as string ?? Baseline.Display,
                SpeakerChoice.SelectedValue as string ?? Baseline.SpeakerId,
                MicrophoneChoice.SelectedValue as string ?? Baseline.MicrophoneId);
            SetProbeError(_environment.Error);
            UpdateSummary(); UpdateSound(); UpdateReadySummary();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { SetProbeError(error.Message); _environment = null; }
        finally { _probing = false; Apply(_client.State); }
    }
    private void SetProbeError(string? error)
    {
        if (error is not null) RecordingError.Text = error;
        else if (_probeError is not null && RecordingError.Text == _probeError)
            RecordingError.Text = _stateError ?? _deviceSelectionError ?? _validationError ?? "";
        _probeError = error;
    }
    private void PopulateDevices(RecordingEnvironment environment, string display, string speaker, string microphone)
    {
        // A failed probe may list a temporary primary screen. Resolve the default only once the catalog is ready.
        if (environment.Ready && _saved is null && _defaultOptions.Display.Length == 0 &&
            environment.Displays.FirstOrDefault(d => d.Primary) is { } primary)
            _defaultOptions = _defaultOptions with { Display = primary.Id };
        if (display.Length == 0) display = Baseline.Display;
        var displays = environment.Displays.ToList();
        if (display.Length == 0 && !environment.Ready)
            displays.Insert(0, new("", "检测后自动选择主屏幕", 0, 0, 0, 0, false));
        else if (display.Length > 0 && !displays.Any(d => d.Id == display))
            displays.Add(new(display, "上次选择的屏幕 · 当前不可用", 0, 0, 0, 0, false));
        DisplayChoice.ItemsSource = displays;
        DisplayChoice.SelectedValue = display;
        RecordingDevice[] AudioChoices(RecordingDevice[] devices, string selected, string defaultLabel, string unavailableLabel)
        {
            var choices = new List<RecordingDevice> { new("default", defaultLabel) };
            choices.AddRange(devices);
            if (!choices.Any(d => d.Id == selected)) choices.Add(new(selected, unavailableLabel));
            return choices.ToArray();
        }
        SpeakerChoice.ItemsSource = AudioChoices(environment.Speakers, speaker, "系统默认输出设备", "上次选择的系统声音设备 · 当前不可用");
        MicrophoneChoice.ItemsSource = AudioChoices(environment.Microphones, microphone, "系统默认麦克风", "上次选择的麦克风 · 当前不可用");
        SpeakerChoice.SelectedValue = speaker; MicrophoneChoice.SelectedValue = microphone;
    }
    private int Fps => int.Parse((string)((ComboBoxItem)FpsChoice.SelectedItem).Tag);
    private int MaximumHeight => int.Parse((string)((ComboBoxItem)QualityChoice.SelectedItem).Tag);
    private int MaximumMegabytesPerHour => BudgetChoice.SelectedItem is ComboBoxItem { Tag: string value } &&
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int budget)
        ? budget : RecordingContract.DefaultMaximumMegabytesPerHour;
    private void UpdateSummary()
    {
        BudgetHint.Text = $"45 分钟约 {MaximumMegabytesPerHour * 3 / 4:N0} MB";
        if (_environment is null) return;
        if (DisplayChoice.SelectedItem is not RecordingDisplay display || !_environment.Displays.Any(d => d.Id == display.Id))
        { CaptureSummary.Text = "所选屏幕当前不可用，请重新检测或明确选择其他屏幕。"; return; }
        var (width, height) = RecordingContract.OutputSize(display.Width, display.Height, MaximumHeight);
        CaptureSummary.Text = $"采集 {display.Width} × {display.Height} → 保存 {width} × {height} · {Fps} fps · MP4";
    }
    private void ChoicesChanged(object sender, SelectionChangedEventArgs e) => FormChanged();
    private void SoundChanged(object sender, RoutedEventArgs e) => FormChanged();
    private void UpdateSound()
    {
        // A settings row's content may not yet have a visual parent on the first layout pass.
        EchoHint.Visibility = SystemSound.IsChecked == true && MicrophoneSound.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        SpeakerChoice.IsEnabled = SystemSound.IsEnabled && SystemSound.IsChecked == true;
        MicrophoneChoice.IsEnabled = MicrophoneSound.IsEnabled && MicrophoneSound.IsChecked == true;
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await ProbeAsync();
    private void BrowseClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择微课保存位置" };
        if (picker.ShowDialog(WorkspacePanel.DialogOwner(this)) == true) OutputDirectory.Text = picker.FolderName;
    }
    private async void StartClicked(object sender, RoutedEventArgs e)
    {
        if (_preparingStart || _savingSettings || !RecordStart.IsEnabled) return;
        RecordingStartRefusal.Text = "";
        var options = OptionsFromForm(); if (options is null) return;
        var sources = RecordingSources.Resolve(options, _environment);
        long generation = ++_startGeneration;
        bool Current() => !_shutdown && generation == _startGeneration && WorkspacePanel.Visible(this) &&
            _client.StateAvailable && !_client.State.Active;
        _preparingStart = true;
        bool syncOptions = false, restoreFocus = false;
        bool explicitSave = _editing && CanSavePreferences && HasDraft;
        Apply(_client.State);
        RecordingPreferenceFeedback.Text = "";
        RecordingError.Text = "";
        try
        {
            var original = _client.CreateManualStart(options);
            string? blocked = null;
            var request = await NoiseManagementDialog.AuthorizeAsync(WorkspacePanel.DialogOwner(this), _endpoint, original,
                reportBlocked: message => blocked = message, stillCurrent: Current, recordingSources: sources,
                verifyInWorkspace: (prepared, state, mode) => sources is null ? Task.FromResult<Guid?>(null) :
                    StartVerification.VerifyAsync(RecordingBodyScroll, _endpoint, prepared, state, mode, "开始手动录课",
                        $"录制屏幕　{sources.DisplayName}　·　{sources.Display.Width} × {sources.Display.Height}", sources.AudioSummary));
            if (!Current()) return;
            if (request is null)
            {
                restoreFocus = blocked is null;
                RecordingError.Text = blocked ?? "已取消，未提交录制请求。";
                return;
            }
            string? refusal = await _client.StartPreparedAsync(request, async () =>
            {
                if (!Current()) return false;
                if (request.NoiseAuthorization.HasValue)
                {
                    await ProbeAsync();
                    if (!Current()) return false;
                    if (sources?.Matches(RecordingSources.Resolve(options, _environment)) != true)
                    {
                        RecordingError.Text = "录制来源已变化或暂时无法核实。请核对屏幕和声音设备，再重新开始。";
                        return false;
                    }
                }
                if (options != OptionsFromForm())
                {
                    RecordingError.Text = "录制选项已变化，请按当前选项重新开始。";
                    return false;
                }
                if (explicitSave)
                {
                    if (!SavePreferences(options, forStart: false)) return false;
                    syncOptions = true;
                }
                else if (_saved is null) SavePreferences(options);
                return true;
            });
            if (!_shutdown && refusal is not null) RecordingStartRefusal.Text = refusal;
            if (_editing && _client.StateAvailable && _client.State is { Active: true, Control.Owner: "Manual" })
                SetEditor(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (Current()) RecordingError.Text = "无法核实录制权限。请检查后台连接后重新开始。";
        }
        finally
        {
            _preparingStart = false;
            Apply(_client.State);
            if (restoreFocus && Current() && RecordStart.IsEnabled) RecordStart.Focus();
        }
        if (syncOptions && !_shutdown) await SyncSettingsAsync(options);
    }
    private RecordingOptions TrimmedOptions() => FormOptions() with { OutputDirectory = OutputDirectory.Text.Trim() };
    private RecordingOptions? OptionsFromForm()
    {
        if (!_client.StateAvailable || _client.State.Active || _probing || _environment?.Ready != true) return null;
        if (DeviceSelectionError() is { } unavailable) { _deviceSelectionError = RecordingError.Text = unavailable; return null; }
        var options = TrimmedOptions();
        if (RecordingContract.Validate(options) is { } error) { _validationError = RecordingError.Text = error; return null; }
        return options;
    }
    private string? DeviceSelectionError()
    {
        if (_environment?.Ready != true) return null;
        if (DisplayChoice.SelectedValue is not string display || !_environment.Displays.Any(d => d.Id == display))
            return "所选屏幕当前不可用，请重新检测或明确选择其他屏幕。";
        if (SystemSound.IsChecked == true && (SpeakerChoice.SelectedValue is not string speaker ||
            !_environment.Speakers.Any(d => speaker == "default" || d.Id == speaker)))
            return "所选系统声音设备当前不可用，请重新检测、明确重选设备或取消该音源。";
        if (MicrophoneSound.IsChecked == true && (MicrophoneChoice.SelectedValue is not string microphone ||
            !_environment.Microphones.Any(d => microphone == "default" || d.Id == microphone)))
            return "所选麦克风当前不可用，请重新检测、明确重选设备或取消该音源。";
        return null;
    }
    private const string PreferencesUnavailable = "录课偏好暂时无法读取，请关闭正在使用该文件的程序后重试。";
    private const string PreferencesDamaged = "录课偏好文件已损坏，已暂停保存。原文件已保留。";
    private void ReadPreferences()
    {
        try
        {
            _preferences = RecordingPreferencesStore.Read(_preferencesPath);
            _preferenceProblem = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _preferences = null;
            _preferenceProblem = PreferencesUnavailable;
        }
    }
    private void ApplySavedOptions(RecordingOptions? options)
    {
        _saved = options;
        _draft = null;
        SetForm(Baseline);
    }
    private void SetForm(RecordingOptions options)
    {
        ClearValidationError();
        _settingForm = true;
        try
        {
            FillForm(options);
            // Keep explicit IDs through an unavailable catalog, without authorizing capture.
            PopulateDevices(_environment ?? new(false, null, [], [], []), options.Display, options.SpeakerId, options.MicrophoneId);
        }
        finally { _settingForm = false; }
        UpdateSummary();
        UpdateSound();
        ShowDirectoryEnd();
    }
    private void FillForm(RecordingOptions options)
    {
        OutputDirectory.Text = options.OutputDirectory;
        SystemSound.IsChecked = options.SystemAudio;
        MicrophoneSound.IsChecked = options.Microphone;
        FpsChoice.SelectedIndex = options.FramesPerSecond == 15 ? 1 : 0;
        QualityChoice.SelectedIndex = options.MaximumHeight == 720 ? 1 : 0;
        BudgetChoice.SelectedValue = options.MaximumMegabytesPerHour.ToString(CultureInfo.InvariantCulture);
        BudgetHint.Text = $"45 分钟约 {MaximumMegabytesPerHour * 3 / 4:N0} MB";
        DisplayChoice.SelectedIndex = SpeakerChoice.SelectedIndex = MicrophoneChoice.SelectedIndex = -1;
    }
    private bool CanSavePreferences => _preferences is { Damage: null };
    private bool CanCheckPreferences => !_probing && !_preparingStart && !_savingSettings && !_client.State.Active;
    private void UpdatePreferenceWarning()
    {
        bool damaged = _preferences?.Damage is not null;
        bool unhealthy = !CanSavePreferences;
        PreferenceWarning.Visibility = unhealthy ? Visibility.Visible : Visibility.Collapsed;
        PreferenceWarningText.Text = _preferenceProblem ?? (damaged ? PreferencesDamaged : "");
        PreferenceConfirmationText.Visibility = _confirmPreferenceRecovery ? Visibility.Visible : Visibility.Collapsed;
        ReloadPreferences.Visibility = _confirmPreferenceRecovery ? Visibility.Collapsed : Visibility.Visible;
        BeginPreferenceRecovery.Visibility = damaged && !_confirmPreferenceRecovery ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPreferenceRecovery.Visibility = CancelPreferenceRecovery.Visibility =
            _confirmPreferenceRecovery ? Visibility.Visible : Visibility.Collapsed;
        ReloadPreferences.IsEnabled = BeginPreferenceRecovery.IsEnabled = ConfirmPreferenceRecovery.IsEnabled = CanCheckPreferences;
    }
    private async void ReloadPreferencesClicked(object sender, RoutedEventArgs e)
    {
        if (!CanCheckPreferences) return;
        _confirmPreferenceRecovery = false;
        ReadPreferences();
        Apply(_client.State);
        if (!CanSavePreferences) return;
        ApplySavedOptions(_preferences!.Options);
        await ProbeAsync();
        RecordingPreferenceFeedback.Text = "已重新读取录课偏好。";
        RecordingPreferenceFeedback.ToolTip = null;
    }
    private void BeginPreferenceRecoveryClicked(object sender, RoutedEventArgs e)
    {
        if (!CanCheckPreferences || _preferences?.Damage is null) return;
        _confirmPreferenceRecovery = true;
        Apply(_client.State);
        CancelPreferenceRecovery.Focus();
    }
    private void CancelPreferenceRecoveryClicked(object sender, RoutedEventArgs e) => CancelRecoveryConfirmation();
    private void CancelRecoveryConfirmation()
    {
        _confirmPreferenceRecovery = false;
        Apply(_client.State);
        BeginPreferenceRecovery.Focus();
    }
    private async void ConfirmPreferenceRecoveryClicked(object sender, RoutedEventArgs e)
    {
        if (!CanCheckPreferences || !_confirmPreferenceRecovery || _preferences?.Damage is not { } damage) return;
        _confirmPreferenceRecovery = false;
        string? backup;
        try
        {
            (_preferences, backup) = RecordingPreferencesStore.BackUpDamage(_preferencesPath, damage);
            _preferenceProblem = _preferences.Damage is not null ? "录课偏好已变化。请重新核对后再恢复。" : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _preferenceProblem = "未能备份原录课偏好。请检查文件是否被占用或有写入权限。";
            Apply(_client.State);
            return;
        }
        Apply(_client.State);
        if (!CanSavePreferences) return;
        ApplySavedOptions(_preferences!.Options);
        await ProbeAsync();
        RecordingPreferenceFeedback.Text = backup is null
            ? "偏好文件已变化，已重新读取当前设置。"
            : "已备份原录课偏好并恢复默认。请核对设置后保存。";
        RecordingPreferenceFeedback.ToolTip = backup;
        _editing = true;
        Apply(_client.State);
        SaveSettings.Focus();
    }
    private bool SavePreferences(RecordingOptions options, bool forStart = true)
    {
        if (!CanSavePreferences) return false;
        try
        {
            var current = RecordingPreferencesStore.Read(_preferencesPath);
            if (current.Damage is not null || current.Options != _saved)
            {
                _preferences = current.Damage is not null ? current : null;
                _preferenceProblem = current.Damage is not null ? null : "录课偏好已变化，请先重新读取。";
                return false;
            }
            RecordingPreferencesStore.Save(_preferencesPath, options, replaceExisting: _saved is not null);
            _preferences = new(options);
            _saved = options;
            RecordingError.Text = "";
            RecordingPreferenceFeedback.SetResourceReference(TextBlock.ForegroundProperty, "TeacherSuccessBrush");
            RecordingPreferenceFeedback.Text = forStart ? "" : "录制设置已保存。";
            RecordingPreferenceFeedback.ToolTip = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordingError.Text = forStart ? "录制设置未能保存；本次使用当前选项。" : "录制设置未能保存到本地。";
            return false;
        }
    }
    private async void SaveSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (_savingSettings || _preparingStart || !SaveSettings.IsEnabled) return;
        bool active = _client.State.Active;
        var options = active && _saved is { } saved
            ? saved with { MaximumMegabytesPerHour = MaximumMegabytesPerHour }
            : OptionsFromForm();
        if (options is null) return;
        if (!SavePreferences(options, forStart: false))
        {
            Apply(_client.State);
            return;
        }
        if (!active)
        {
            if (OutputDirectory.Text != options.OutputDirectory) OutputDirectory.Text = options.OutputDirectory;
            if (_returnToPlan is null) _editing = false;
        }
        if (active && _draft is not null)
        {
            var parked = _draft with { MaximumMegabytesPerHour = options.MaximumMegabytesPerHour };
            _draft = parked == options ? null : parked;
        }
        await SyncSettingsAsync(options, budgetOnly: active);
    }
    private void UpdateReadySummary()
    {
        var deviceError = DeviceSelectionError();
        if (_deviceSelectionError is not null)
        {
            if (RecordingError.Text == _deviceSelectionError) RecordingError.Text = deviceError ?? "";
            _deviceSelectionError = deviceError;
        }
        string AudioSource(bool enabled, ComboBox choice, RecordingDevice[] devices)
        {
            if (!enabled) return "关闭";
            if (choice.SelectedValue is not string id) return "待选择";
            return RecordingSources.Find(devices, id) is { } resolved ? RecordingSources.DeviceName(resolved) :
                (choice.SelectedItem as RecordingDevice)?.Label ?? "待核实";
        }
        var display = DisplayChoice.SelectedItem as RecordingDisplay;
        ReadyBudget.Text = BudgetHint.Text;
        ReadyDirectory.Text = string.IsNullOrWhiteSpace(OutputDirectory.Text) ? "尚未选择文件夹" : OutputDirectory.Text;
        if (_probing || deviceError is not null || display is null || _environment is not { Ready: true } environment)
        {
            ReadySources.Visibility = Visibility.Collapsed;
            ReadySummary.Visibility = Visibility.Visible;
            ReadySummary.Text = _probing ? "正在检测录制来源…" :
                deviceError ?? _environment?.Error ?? "录制来源尚未就绪，请检查录制设置。";
            ReadyDisplay.Text = ReadySpeaker.Text = ReadyMicrophone.Text = ReadyFormat.Text = "";
            return;
        }
        ReadySources.Visibility = Visibility.Visible;
        ReadySummary.Visibility = Visibility.Collapsed;
        ReadySummary.Text = "";
        ReadyDisplay.Text = string.IsNullOrWhiteSpace(display.Label) ? display.Id : display.Label;
        ReadySpeaker.Text = AudioSource(SystemSound.IsChecked == true, SpeakerChoice, environment.Speakers);
        ReadyMicrophone.Text = AudioSource(MicrophoneSound.IsChecked == true, MicrophoneChoice, environment.Microphones);
        ReadyFormat.Text = CaptureSummary.Text;
    }
    private async void PauseClicked(object sender, RoutedEventArgs e) => await _client.SendAsync(_client.State.Phase == "Paused" ? "resume" : "pause");
    private void StopClicked(object sender, RoutedEventArgs e) =>
        AutomaticRecordingReview.ReviewStop(StopReview, RecordStop, RecordingActions, _client, message => RecordingStartRefusal.Text = message);
    private void Apply(RecordingState state)
    {
        bool available = _client.StateAvailable;
        string? visiblePhase = available ? state.Phase : null;
        bool phaseChanged = visiblePhase != _lastVisiblePhase;
        _lastVisiblePhase = visiblePhase;
        if (phaseChanged && available && state.Active) RecordingStartRefusal.Text = "";
        if (available && !state.Active) ReturnFromBudgetEditor();
        StopReview.Revalidate();
        if (_preparingStart && (!available || state.Active))
        {
            _startGeneration++;
            StartVerification.Cancel();
        }
        if (_viewReady && _probeWhenIdle && !state.Active && available && !_probing)
        { _probeWhenIdle = false; _ = ProbeAsync(); }
        bool fromPlan = _returnToPlan is not null;
        bool live = available && state.Active && !_editing;
        RecordingHeading.Text = !available ? "录制状态未确认" : _editing ? "录制设置" :
            state.Active ? state.Control?.Owner switch
            {
                "Automatic" => "自动录课",
                "Manual" => "手动录课",
                _ => "当前录课"
            } : "录课控制";
        LiveDashboard.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        RecordingClock.Visibility = !live && available && state.Phase != "Idle" ? Visibility.Visible : Visibility.Collapsed;
        RecordingButtons.HorizontalAlignment = live ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        RecordingMessage.TextAlignment = live ? TextAlignment.Center : TextAlignment.Left;
        SessionSummary.Margin = new Thickness(0, live ? 0 : 10, 0, 0);
        RecordingSettings.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        IdleRecordingSummary.Visibility = !state.Active && !_editing ? Visibility.Visible : Visibility.Collapsed;
        EditSettings.Content = _draft is null ? "修改录制设置" : "继续编辑";
        SaveSettings.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        ReturnRecordingSettings.Visibility = fromPlan || _editing ? Visibility.Visible : Visibility.Collapsed;
        ReturnRecordingSettings.Content = fromPlan ? "返回自动安排" : "返回录制";
        EditActiveBudget.Visibility = state.Active && !_editing ? Visibility.Visible : Visibility.Collapsed;
        BudgetNextSessionHint.Visibility = state.Active ? Visibility.Visible : Visibility.Collapsed;
        UpdateReadySummary();
        var elapsed = TimeSpan.FromSeconds(Math.Max(0, state.Seconds));
        RecordingClock.Text = available ? $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : "—";
        var phase = HomeRecordingPresentation.Phase(state.Phase, available);
        RecordingPhase.Text = phase.Text;
        HomeRecordingPresentation.ShowMark(RecordingPhaseMark, phase.Mark, phase.Brush);
        RecordingMessage.Text = !available ? "正在重新连接，暂时无法确认录课是否已停止。" :
            _preparingStart && !state.Active ? "正在确认录制状态…" :
            state.Active && state.Control?.Owner == "Automatic" ? state.Message + "  停止并保存只结束本场，后续安排不变。" :
            state.Message;
        if (state.Error is not null) RecordingError.Text = state.Error;
        else if (phaseChanged && (state.Active || state.Phase == "Saved") ||
            _stateError is not null && RecordingError.Text == _stateError) RecordingError.Text = "";
        // A fresh state clears its old error without hiding unrelated form/device feedback.
        _stateError = state.Error;
        UpdateStatistics(state, available);
        bool canEdit = available && !_probing && !_preparingStart && !_savingSettings;
        bool captureSettings = canEdit && !state.Active;
        RecordingSettings.IsEnabled = canEdit;
        DisplayChoice.IsEnabled = QualityChoice.IsEnabled = FpsChoice.IsEnabled = captureSettings;
        SystemSound.IsEnabled = MicrophoneSound.IsEnabled = captureSettings;
        OutputDirectory.IsEnabled = BrowseRecordingDirectory.IsEnabled = RefreshDevicesButton.IsEnabled = captureSettings;
        BudgetChoice.IsEnabled = canEdit && (!state.Active || CanSavePreferences && _saved is not null);
        EditSettings.IsEnabled = !_preparingStart && !_savingSettings;
        ReturnRecordingSettings.IsEnabled = !_preparingStart;
        EditActiveBudget.IsEnabled = canEdit && CanSavePreferences && _saved is not null;
        UpdateSound();
        RecordStart.Visibility = state.Active || fromPlan ? Visibility.Collapsed : Visibility.Visible;
        RecordStart.IsEnabled = available && !state.Active && !_probing && !_preparingStart && !_savingSettings &&
            !_confirmPreferenceRecovery && _environment?.Ready == true;
        SaveSettings.Content = state.Active ? "保存体积档位" : "保存录制设置";
        UpdateSettingsNotice();
        SaveSettings.IsEnabled = _editing && canEdit && CanSavePreferences && (state.Active ? _saved is not null : RecordStart.IsEnabled);
        UpdatePreferenceWarning();
        RecordPause.Visibility = RecordStop.Visibility = state.Active ? Visibility.Visible : Visibility.Collapsed;
        RecordPause.IsEnabled = RecordStop.IsEnabled = available && !state.Busy;
        RecordPause.Content = state.Phase == "Paused" ? "继续录制" : "暂停";
        OpenVideo.Visibility = available && state.Phase == "Saved" && !string.IsNullOrWhiteSpace(state.OutputFile) ? Visibility.Visible : Visibility.Collapsed;
        OpenFolder.Visibility = Visibility.Visible;
        OpenFolder.Content = available && state.Phase == "Failed" && !string.IsNullOrWhiteSpace(state.RecoveryDirectory) ? "打开保留片段" : "打开文件夹";
    }
    private void UpdateStatistics(RecordingState state, bool available)
    {
        bool hasStatistics = available && state.Phase is ("Recording" or "Pausing" or "Paused" or "Saving" or "Saved" or "Failed");
        RecordingStatistics.Visibility = hasStatistics ? Visibility.Visible : Visibility.Collapsed;
        if (!hasStatistics) RecordingStatistics.IsExpanded = false;
        RecordingStatistics.Header = hasStatistics ? $"录制详情 · {state.Bytes / 1_000_000d:N1} MB" : "录制详情";
        bool dropped = hasStatistics && state.DroppedFrames > 0;
        bool audio = hasStatistics && state.AudioOverruns > 0;
        CaptureWarningText.Text = (dropped, audio) switch
        {
            (true, true) => "本场出现丢帧和音频缓冲异常，画面和声音可能不连续。",
            (true, false) => "本场出现丢帧，画面可能不连续。",
            (false, true) => "本场出现音频缓冲异常，声音可能不连续。",
            _ => ""
        };
        CaptureWarning.Visibility = dropped || audio ? Visibility.Visible : Visibility.Collapsed;
        RecordedFrames.Text = hasStatistics ? $"{state.Frames:N0}" : "";
        RecordedSize.Text = hasStatistics ? $"{state.Bytes / 1_000_000d:F1}" : "";
        DroppedFrames.Text = hasStatistics ? $"{state.DroppedFrames:N0}" : "";
        AudioOverruns.Text = hasStatistics ? $"{state.AudioOverruns:N0}" : "";
        RecordingMetrics.Text = !available ? "录制时长和统计待更新，恢复连接后重新读取。" :
            state.Phase == "Idle" ? "低帧率适合课件与讲解，快速视频和动画会不够流畅。" : "";
        RecordingMetrics.Visibility = RecordingMetrics.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private void HideClicked(object sender, RoutedEventArgs e) { if (WorkspaceReturn is { } back) back(); else Hide(); }
    private void OpenVideoClicked(object sender, RoutedEventArgs e) => OpenPath(_client.State.OutputFile);
    private void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        var state = _client.State;
        string? folder = _client.StateAvailable && state.Phase == "Failed" ? state.RecoveryDirectory :
            _client.StateAvailable && state.Phase == "Saved" && state.OutputFile is { } file ? Path.GetDirectoryName(file) : null;
        OpenPath(string.IsNullOrWhiteSpace(folder) ? OutputDirectory.Text.Trim() : folder);
    }
    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        { RecordingError.Text = "请先填写有效的保存位置，或选择要打开的视频。"; return; }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        { RecordingError.Text = "无法打开该位置，请检查保存位置是否有效、文件是否已移动。"; }
    }
}
