using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ExamAwareWindow
{
    private enum ConnectionStep { Path, Plugin, Pairing, Verify }

    private ConnectionStep? _selectedConnectionStep;
    private const string PairingExportedMessage = "配对文件已导出。到 ExamAware2 主页选择「连接 NPEduTools」导入，完成后可删除该文件。";
    private bool _manageConnection, _firstSetup, _pairingExported;

    private void UpdateConnectionColumns(double width)
    {
        bool stacked = width < 840;
        Grid.SetColumn(ConnectionSummaryActions, stacked ? 0 : 1);
        Grid.SetRow(ConnectionSummaryActions, stacked ? 1 : 0);
        ConnectionSummaryGrid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : GridLength.Auto;
        ConnectionSummaryActions.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(24, 0, 0, 0);
        ConnectionSummaryActions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void RenderConnectionSteps(ExamAwareStatus? state, bool needsExecutable)
    {
        bool current = state is not null && !_workspaceAwaitingStatus;
        bool hasPath = current && !needsExecutable;
        bool connected = current && state!.BridgeState == "Connected";
        bool canConfigure = current && state!.BridgeState != "Unavailable";
        bool initialSetup = needsExecutable || !connected && _firstSetup;
        bool showSteps = canConfigure && (_manageConnection || initialSetup);
        var recommended = !hasPath ? ConnectionStep.Path :
            connected || _wasConnected || _pairingExported ? ConnectionStep.Verify : ConnectionStep.Plugin;
        var step = _selectedConnectionStep ?? recommended;

        bool returnFocus = connected && !showSteps && ConnectionSteps.IsKeyboardFocusWithin;
        ConnectionSteps.Visibility = StepVisibility(showSteps);
        ConnectionMaintenance.Visibility = StepVisibility(_manageConnection);
        PathStepBody.Visibility = StepVisibility(step == ConnectionStep.Path);
        PluginStepBody.Visibility = StepVisibility(step == ConnectionStep.Plugin);
        PairingStepBody.Visibility = StepVisibility(step == ConnectionStep.Pairing);
        VerifyStepBody.Visibility = StepVisibility(step == ConnectionStep.Verify);

        UpdatePathEditor();
        PluginStepState.Text = connected ? "桥接已响应" : "在 ExamAware2 中操作";
        PairingStepState.Text = connected ? "已认证" : _pairingExported ? "等待在 ExamAware2 导入" : "待核对";
        VerifyStepState.Text = state?.BridgeState == "UnsupportedVersion" ? "版本不支持" :
            connected ? "已连接" : _pairingExported ? "等待回报" : "待核对";

        StartButton.Visibility = StepVisibility(canConfigure && hasPath);
        StartButton.Style = (Style)FindResource(showSteps && step != ConnectionStep.Verify ? "TeacherQuiet" : "TeacherPrimary");
        ConfigureButton.Content = _manageConnection ? "收起配置" : "管理连接";
        ConfigureButton.Visibility = StepVisibility(canConfigure && (!initialSetup || _manageConnection));
        ConnectionSummaryActions.Visibility = StepVisibility(StartButton.Visibility == Visibility.Visible || ConfigureButton.Visibility == Visibility.Visible);
        if (returnFocus) ConfigureButton.Focus();
    }

    private static Visibility StepVisibility(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void ConfigureClicked(object sender, RoutedEventArgs e)
    {
        _manageConnection = !_manageConnection;
        _selectedConnectionStep = _manageConnection && (HasPathDraft || _state?.BridgeState == "Connected") ? ConnectionStep.Path : null;
        Render(_state);
    }

    private void ConnectPathStepClicked(object sender, RoutedEventArgs e) => SelectConnectionStep(ConnectionStep.Path);
    private void ConnectPluginStepClicked(object sender, RoutedEventArgs e) => SelectConnectionStep(ConnectionStep.Plugin);
    private void ConnectPairingStepClicked(object sender, RoutedEventArgs e) => SelectConnectionStep(ConnectionStep.Pairing);
    private void ConnectVerifyStepClicked(object sender, RoutedEventArgs e) => SelectConnectionStep(ConnectionStep.Verify);

    private void SelectConnectionStep(ConnectionStep step)
    {
        _selectedConnectionStep = step;
        Render(_state);
    }

    private string _registeredPath = "";
    private string? _savingPath;
    private string? _pathReceipt;
    private bool HasPathDraft => !SamePath(Executable.Text, _registeredPath);

    private static bool SamePath(string left, string right)
    {
        static string Comparable(string text)
        {
            string path = text.Trim();
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return path;
            try { return Path.GetFullPath(path); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        }
        return string.Equals(Comparable(left), Comparable(right), StringComparison.OrdinalIgnoreCase);
    }

    private void SyncRegisteredPath(ExamAwareStatus? state)
    {
        if (_workspaceAwaitingStatus || state is null or { BridgeState: "Unavailable" }) return;
        var next = state.ExecutablePath ?? "";
        if (next == _registeredPath) return;
        // Only replace a clean editor. Even reverting to the old location during a save is an edit.
        bool follow = !HasPathDraft && (_savingPath is null || SamePath(Executable.Text, _savingPath));
        _registeredPath = next;
        if (follow) Executable.Text = next;
    }

    private void ConfirmSavedPath(string path)
    {
        bool unchanged = _savingPath is not null && SamePath(Executable.Text, _savingPath);
        _registeredPath = path;
        if (unchanged) Executable.Text = path;
        else if (HasPathDraft) _selectedConnectionStep = ConnectionStep.Path;
    }

    private void ExecutableChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveProgramButton is null || BrowseProgramButton is null) return;
        if (_pathReceipt is not null && Message.Text == _pathReceipt) Message.Text = "";
        _pathReceipt = null;
        UpdatePathEditor();
    }

    private void UpdatePathEditor()
    {
        bool current = !_workspaceAwaitingStatus && _state is { BridgeState: not "Unavailable" };
        bool dirty = HasPathDraft;
        bool hasInput = !string.IsNullOrWhiteSpace(Executable.Text);
        bool submitting = _savingPath is not null && SamePath(Executable.Text, _savingPath);
        bool save = current && !_busy && dirty && hasInput;
        SaveProgramButton.IsEnabled = save;
        SaveProgramButton.Style = (Style)FindResource(save ? "TeacherPrimary" : "TeacherButton");
        BrowseProgramButton.Style = (Style)FindResource(hasInput ? "TeacherButton" : "TeacherPrimary");
        PathStepState.Text = submitting ? "正在保存" : dirty ? "未保存" : !current ? "待核实" :
            _registeredPath.Length == 0 ? "待登记" : "已保存";
        PathStepState.SetResourceReference(TextBlock.ForegroundProperty, dirty ? "TeacherWarningBrush" : "TeacherMutedBrush");
        PathDraftNotice.Visibility = StepVisibility(dirty);
        PathDraftNotice.Text = !dirty ? "" : submitting ? "正在保存程序位置…" :
            !current ? "已保留输入的位置，连接恢复后将核对保存状态。" :
            _registeredPath.Length == 0 ? "程序位置尚未保存。" : "程序位置尚未保存，打开时仍使用已登记的位置。";
        RegisteredPathRow.Visibility = StepVisibility(dirty && current);
        RegisteredPathText.Text = _registeredPath.Length == 0 ? "尚未登记程序位置" : $"已登记 · {_registeredPath}";
        RestorePathButton.Content = _registeredPath.Length == 0 ? "清空" : "还原位置";
        RestorePathButton.IsEnabled = current && !_busy && dirty;
    }

    private void RestorePathClicked(object sender, RoutedEventArgs e)
    {
        if (!RestorePathButton.IsEnabled) return;
        Executable.Text = _registeredPath;
        Executable.Focus();
    }

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (!SaveProgramButton.IsEnabled || !HasPathDraft) return;
        _savingPath = Executable.Text.Trim();
        try { await RunAsync("examaware.config.set", true); }
        finally
        {
            _savingPath = null;
            if (!_closing) UpdatePathEditor();
        }
    }

    private void ConnectionChanged(string capability)
    {
        _pairingExported = false;
        _selectedConnectionStep = capability == "examaware.pairing.reset" ? ConnectionStep.Pairing : null;
        if (capability == "examaware.pairing.reset") _manageConnection = true;
    }
}
