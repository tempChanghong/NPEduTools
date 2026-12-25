using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class RecordingWindow
{
    // Park the editor separately. The idle summary and one-click start always
    // share the same controls, restored to saved options when the editor closes.
    private RecordingOptions? _draft;
    private RecordingOptions Baseline => _saved ?? _defaultOptions;
    private string? _validationError;
    private bool _settingForm;
    private bool _editingBudget;

    private RecordingOptions FormOptions() => new(DisplayChoice.SelectedValue as string ?? "", OutputDirectory.Text, Fps, MaximumHeight,
        SystemSound.IsChecked == true, MicrophoneSound.IsChecked == true, SpeakerChoice.SelectedValue as string ?? "default",
        MicrophoneChoice.SelectedValue as string ?? "default", MaximumMegabytesPerHour);

    private bool HasDraft => _editing && FormOptions() != Baseline;

    private void ClearValidationError()
    {
        if (_validationError is not null && RecordingError.Text == _validationError)
            RecordingError.Text = _stateError ?? _probeError ?? _deviceSelectionError ?? "";
        _validationError = null;
    }

    private void FormChanged()
    {
        if (!_viewReady || _settingForm || _probing) return;
        if (_validationError is not null && RecordingContract.Validate(TrimmedOptions()) != _validationError)
            ClearValidationError();
        RecordingPreferenceFeedback.Text = "";
        ShowDirectoryEnd();
        UpdateSummary();
        UpdateSound();
        UpdateReadySummary();
        UpdateSettingsNotice();
    }

    private void ShowDirectoryEnd()
    {
        var path = OutputDirectory.Text.Trim().TrimEnd('\\', '/');
        FolderName.Text = path.Length > 32 ? path[(path.LastIndexOfAny(['\\', '/']) + 1)..] : "";
        if (OutputDirectory.IsKeyboardFocusWithin) return;
        OutputDirectory.CaretIndex = OutputDirectory.Text.Length;
        OutputDirectory.ScrollToHorizontalOffset(double.MaxValue);
    }

    private void DirectoryLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ShowDirectoryEnd();

    private void SetEditor(bool edit)
    {
        if (_editing == edit) return;
        if (!edit && HasDraft)
        {
            ParkDraft();
        }
        _editingBudget = edit && _client.State.Active;
        _editing = edit;
        if (edit && !_editingBudget) ResumeDraft();
        if (!_savingSettings) RecordingPreferenceFeedback.Text = "";
        Apply(_client.State);
        if (edit) ShowDirectoryEnd();
    }

    private void ParkDraft()
    {
        // A budget-only edit must never discard a parked folder or device selection.
        _draft = _editingBudget && _draft is { } parked
            ? parked with { MaximumMegabytesPerHour = MaximumMegabytesPerHour }
            : FormOptions();
        SetForm(Baseline);
    }

    private void ResumeDraft()
    {
        if (_draft is not { } draft) return;
        _draft = null;
        SetForm(draft);
    }

    private void ReturnFromBudgetEditor()
    {
        if (!_editingBudget) return;
        if (HasDraft) ParkDraft();
        _editingBudget = false;
        ResumeDraft();
    }

    internal void ShowSettingsPanel(Action? returnToPlan = null)
    {
        _returnToPlan = returnToPlan;
        SetEditor(true);
        Apply(_client.State);
    }

    internal void ClearPlanSettingsReturn()
    {
        if (_returnToPlan is null) return;
        _returnToPlan = null;
        SetEditor(false);
    }

    private void EditSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (_returnToPlan is { } back) { ClearPlanSettingsReturn(); back(); return; }
        SetEditor(!_editing);
    }

    private void ResetDraftClicked(object sender, RoutedEventArgs e)
    {
        if (!CanCheckPreferences || !_editing) return;
        _draft = null;
        SetForm(Baseline);
        RecordingPreferenceFeedback.Text = "";
        Apply(_client.State);
        DisplayChoice.Focus();
    }

    private void UpdateSettingsNotice()
    {
        bool active = _client.State.Active;
        bool dirty = HasDraft;
        string? issue = _client.NextSettingsIssue;
        var hint = dirty ? "有未保存的更改" : _draft is not null && !active ? "有未保存的更改，本次录制使用原设置。" : "";
        if (issue is not null && (_client.AutomaticAvailable || !RecordingPreferenceFeedback.Text.Contains(issue)))
            hint = hint.Length == 0 ? issue : hint + "  ·  " + issue;
        DraftStatus.Text = hint;
        SettingsNotice.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ResetDraft.Visibility = dirty && !active ? Visibility.Visible : Visibility.Collapsed;
        ResetDraft.IsEnabled = CanCheckPreferences;
        CheckSettings.Visibility = issue is not null && _saved is not null ? Visibility.Visible : Visibility.Collapsed;
        CheckSettings.IsEnabled = !_savingSettings && !_preparingStart && !_probing &&
            _client.AutomaticAvailable && _client.Automatic.Enabled;
        RecordStart.Content = dirty && CanSavePreferences ? "保存并开始录制" : "开始录制";
    }

    private async void CheckSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (_savingSettings || _preparingStart || _saved is not { } saved || !CheckSettings.IsEnabled) return;
        await SyncSettingsAsync(saved, checkOnly: true);
    }

    private async Task SyncSettingsAsync(RecordingOptions options, bool budgetOnly = false, bool checkOnly = false)
    {
        if (_client.AutomaticAvailable && !_client.Automatic.Enabled)
        {
            _client.SetNextSettingsIssue(null);
            RecordingPreferenceFeedback.Text = budgetOnly ? "体积档位已保存，本场保持原设置。" : "录制设置已保存。";
            Apply(_client.State);
            return;
        }
        _savingSettings = true;
        RecordingPreferenceFeedback.SetResourceReference(TextBlock.ForegroundProperty, "TeacherMutedBrush");
        RecordingPreferenceFeedback.Text = checkOnly ? "正在核对自动录课设置…" : "已保存到本地，正在等待录课后台确认…";
        Apply(_client.State);
        string? notice;
        try
        {
            notice = budgetOnly ? await _client.UpdateAutomaticRecordingBudgetAsync(options.MaximumMegabytesPerHour)
                : await _client.SyncAutomaticOptionsAsync(options, checkOnly);
        }
        finally { _savingSettings = false; }
        if (_shutdown) return;
        bool off = _client.AutomaticAvailable && !_client.Automatic.Enabled;
        if (!budgetOnly || off) _client.SetNextSettingsIssue(off ? null : notice);
        RecordingPreferenceFeedback.SetResourceReference(TextBlock.ForegroundProperty, notice is null ? "TeacherSuccessBrush" : "TeacherWarningBrush");
        if (off) RecordingPreferenceFeedback.Text = "录制设置已保存到本地，自动录课已关闭。";
        else if (notice is null)
            RecordingPreferenceFeedback.Text = budgetOnly ? "体积档位已保存，下一场录制生效。" : "下一场自动录课将使用已保存的设置。";
        else if (budgetOnly || !_client.AutomaticAvailable)
            RecordingPreferenceFeedback.Text = checkOnly ? notice : "已保存到本地。" + notice;
        else RecordingPreferenceFeedback.Text = "";
        Apply(_client.State);
    }
}
