using System.IO;
using System.Windows;
using System.Windows.Automation;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    // A read failure or uncertain write belongs to the configuration, not to the edited text.
    private string? _configurationWarning;
    private bool HasPathConflict => _classIslandPathDraftRevision is not null;
    private bool CanSavePath => !_actionInProgress && !_adminBusy && !_exitBusy &&
        HasClassIslandPathDraft && !HasPathConflict && _configurationWarning is null;
    private bool HasClassIslandPathDraft => !PathInputMatches(_savedPath);
    private bool PathInputMatches(string? path) =>
        string.Equals(ExecutablePathBox.Text.Trim(), path ?? "", StringComparison.OrdinalIgnoreCase);

    private void RefreshPathEditor(string? feedback = null)
    {
        bool draft = HasClassIslandPathDraft;
        if (!draft) _classIslandPathDraftRevision = null;
        bool canRestore = draft && !string.IsNullOrWhiteSpace(_savedPath);
        ClassIslandPathDraft.Visibility = draft ? Visibility.Visible : Visibility.Collapsed;
        ClassIslandPathDraft.Text = HasPathConflict ? "后台已更改程序位置，当前输入尚未保存" : "新位置尚未保存";
        AutomationProperties.SetItemStatus(ExecutablePathBox, draft ? ClassIslandPathDraft.Text : "");
        RestoreExecutableButton.Visibility = SavedClassIslandLocation.Visibility =
            canRestore ? Visibility.Visible : Visibility.Collapsed;
        KeepPathDraftButton.Visibility = HasPathConflict ? Visibility.Visible : Visibility.Collapsed;
        if (!canRestore) SavedClassIslandLocation.IsExpanded = false;
        ConfigurationMessage.Text = _configurationWarning ?? PathFeedback(feedback, canRestore);
        RefreshAdminControls();
    }

    private string PathFeedback(string? feedback, bool canRestore)
    {
        if (HasPathConflict) return canRestore
            ? "请核对已保存的位置。选择“保留输入”后，可继续修改或保存。"
            : "后台已清除程序位置。选择“保留输入”后可重新保存。";
        if (feedback is not null) return feedback;
        if (HasClassIslandPathDraft) return string.IsNullOrWhiteSpace(ExecutablePathBox.Text)
            ? "请选择 ClassIsland 程序，或还原已保存位置。" : "保存后，ClassIsland 将从新位置启动。";
        return _savedPath is null ? "请选择本机 ClassIsland 程序，然后保存路径。" : "当前输入与已保存的位置一致。";
    }

    private void RestoreExecutableClicked(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress || !HasClassIslandPathDraft || string.IsNullOrWhiteSpace(_savedPath)) return;
        ExecutablePathBox.Text = _savedPath;
        ExecutablePathBox.Focus();
    }

    private void KeepPathDraftClicked(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress || _configurationWarning is not null || !HasPathConflict) return;
        _classIslandPathDraftRevision = null;
        RefreshPathEditor("已保留当前输入。保存后将替换已保存的位置。");
        ExecutablePathBox.Focus();
    }

    private void WarnPathConfiguration(string message)
    {
        _configurationWarning = message;
        StartButton.IsEnabled = false;
        RefreshPathEditor();
    }

    private void ApplyClassIslandConfiguration(LaunchData data, string? submittedPath = null, bool reload = false)
    {
        if (_configurationLoaded && data.Settings.Revision < _configurationRevision) return;
        if (data.StorageWarning is { } warning)
        {
            WarnPathConfiguration(warning);
            return;
        }
        bool changed = data.Settings.Revision != _configurationRevision ||
            !string.Equals(data.Settings.ExecutablePath, _savedPath, StringComparison.OrdinalIgnoreCase);
        if (_configurationLoaded && !changed && !reload && submittedPath is null)
        {
            if (_configurationWarning is not null)
            {
                _configurationWarning = null;
                RefreshPathEditor();
            }
            return;
        }

        // A read never authorizes overwriting a newer revision. Only an acknowledged save
        // or an explicit choice in the editor can move a pending edit onto the new baseline.
        bool keepDraft = (submittedPath is null ? HasClassIslandPathDraft : !PathInputMatches(submittedPath))
            && !PathInputMatches(data.Settings.ExecutablePath);
        if (keepDraft && submittedPath is null && _hasReadLaunchConfiguration && changed)
            _classIslandPathDraftRevision ??= _configurationRevision;
        else if (!keepDraft || submittedPath is not null)
            _classIslandPathDraftRevision = null;
        _configurationRevision = data.Settings.Revision;
        _savedPath = data.Settings.ExecutablePath;
        _configurationLoaded = _hasReadLaunchConfiguration = true;
        _configurationWarning = null;
        if (!string.Equals(_restartOfferedFor, _savedPath, StringComparison.OrdinalIgnoreCase))
        {
            _restartOfferedFor = null;
            StartButton.Content = "启动";
        }
        SavedExecutablePath.Text = _savedPath ?? "";
        SavedLocationSummary.Text = _savedPath is null ? "" : "已保存的文件夹 · " + Path.GetDirectoryName(_savedPath);
        if (!keepDraft) ExecutablePathBox.Text = _savedPath ?? "";
        RefreshPathEditor((submittedPath, keepDraft) switch
        {
            (null, true) => "已读取保存的位置，保留了当前输入。",
            (not null, true) => "上次提交的位置已保存。当前输入仍需保存。",
            (not null, false) => "ClassIsland 程序位置已保存。",
            _ => null
        });
    }
}
