using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class SoundMeterWindow : Window
{
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _busy;
    private readonly CalibrationUiOrder _order = new();
    private NoiseProtectionState? _access;
    private SoundMeterDevice? _previousMeter;
    private Action? _workspaceChanged;
    private bool _catalogVerified;

    internal void UseUsbWorkspace(SoundMeterDevice? previous, Action changed)
    {
        _previousMeter = previous;
        _workspaceChanged = changed;
        if (Content is FrameworkElement root) root.Tag = "UsbWorkspace";
        if (FindName("MeterHeadingBlock") is FrameworkElement heading) heading.Visibility = Visibility.Collapsed;
        MeterSelection.Visibility = Visibility.Collapsed;
        ListDevices.SetResourceReference(StyleProperty, "TeacherPrimary");
        OpenReference.Content = "下一步";
        Message.Text = "";
        if (previous is not null) Message.Text = "验证后将查找上次使用的声级计。";
    }

    internal string UsbWorkspaceContext => _busy ? "正在核对管理口令和仪表" :
        Devices.SelectedItem is SoundMeterDevice selected ? $"声级计 · {selected.Name}　|　已选定，尚未开始采样" :
        _catalogVerified ? "口令已验证　|　" + (Devices.Items.Count > 0 ? "请选声级计" : "尚未找到可用声级计") :
        _previousMeter is { } previous ? $"上次仪表 · {previous.Name}　|　本次待核对" : "请验证管理口令并查找声级计";

    internal void FocusUsbCredential() => Dispatcher.InvokeAsync(() => ManagementSecret.Focus(), DispatcherPriority.Input);

    private void MeterLayoutChanged(object sender, SizeChangedEventArgs e) => ArrangeMeterDiagnostics(e.NewSize.Width);
    private void MeterDiagnosticsChanged(object sender, RoutedEventArgs e) =>
        ArrangeMeterDiagnostics((WorkspacePanel.View(this) as FrameworkElement)?.ActualWidth ?? 0);

    private void ArrangeMeterDiagnostics(double width)
    {
        if (DiagnosticDetails is null || FindName("MeterLayout") is not Grid { ColumnDefinitions.Count: >= 2 } layout ||
            FindName("MeterDiagnosticPane") is not FrameworkElement diagnostics) return;
        bool twoColumns = width >= 770 && WorkspacePanel.DialogOwner(this).ActualWidth >= 930 && DiagnosticDetails.IsExpanded;
        layout.ColumnDefinitions[1].Width = new GridLength(twoColumns ? 1 : 0, GridUnitType.Star);
        Grid.SetColumn(diagnostics, twoColumns ? 1 : 0);
        Grid.SetRow(diagnostics, twoColumns ? 0 : 1);
        diagnostics.Margin = twoColumns ? new Thickness(12, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }
    private bool ShowAccess(NoiseProtectionState? state, bool invalidateOnChange = false)
    {
        bool reset = (invalidateOnChange || CredentialsPanel.Visibility == Visibility.Collapsed) &&
            (state?.ManagementSource != _access?.ManagementSource || state?.CredentialRevision != _access?.CredentialRevision ||
                state?.InstanceId != _access?.InstanceId);
        if (reset) ResetCredentials();
        _access = state; ManagementLabel.Text = CalibrationAccess.Label(state); ManagementHint.Text = CalibrationAccess.Hint(state);
        ConfigureManagement.IsEnabled = !_busy && state?.ManagementSource != "School";
        _workspaceChanged?.Invoke();
        return reset;
    }
    private void ResetCredentials()
    {
        _catalogVerified = false;
        if (_workspaceChanged is not null) MeterSelection.Visibility = Visibility.Collapsed;
        CredentialsPanel.Visibility = Visibility.Visible; ResetVerification.Visibility = Visibility.Collapsed;
        ManagementSecret.Clear(); Devices.ItemsSource = null;
        ReadMeter.IsEnabled = OpenReference.IsEnabled = false;
        ClearReading("请重新验证管理口令并查找仪表。");
        _workspaceChanged?.Invoke();
    }
    private void ResetVerificationClicked(object sender, RoutedEventArgs e)
    { if (!_busy) ResetCredentials(); }
    private async Task<bool> ReadAccessAsync(CancellationToken token, long stamp)
    {
        var reply = await HostClient.RequestAsync(_pipe, "noise.management.status", token);
        return _order.Current(stamp) && !_lifetime.IsCancellationRequested && ShowAccess(reply.NoiseProtection);
    }
    private long? _received;
    public SoundMeterWindow(string pipe)
    {
        _pipe = pipe; InitializeComponent(); DesktopDialogSizing.Attach(this, pipe);
        _expiry.Tick += (_, _) => { if (_received is { } at && Stopwatch.GetElapsedTime(at).TotalSeconds >= 3) ClearReading("本次诊断读数已隐藏。需要时可重新读取。"); };
        Loaded += async (_, _) => { _expiry.Start();
            if (_busy) return; // The explicit lookup already reads the access state.
            long stamp = _order.Advance(); using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(3500);
            try { await ReadAccessAsync(deadline.Token, stamp); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException) { if (_order.Current(stamp) && !_lifetime.IsCancellationRequested) ShowAccess(null); } }; // Never enumerates/opens hardware on load.
        Closed += (_, _) => { _expiry.Stop(); _order.Advance(); _lifetime.Cancel(); _workspaceChanged = null; ManagementSecret.Clear(); ClearReading("窗口已关闭。"); };
    }
    private void ClearReading(string? message = null)
    { _received = null; Reading.Text = "—"; Mode.Text = ""; if (message is not null) Message.Text = message; }
    internal async Task ExecuteAsync(string action)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        var selected = Devices.SelectedItem as SoundMeterDevice;
        var command = new SoundMeterCommand(action, ManagementSecret.Password, action == "read" ? selected?.Path : null);
        if (!SoundMeterContract.Valid(command))
        {
            ClearReading(action == "list" ? $"请输入{ManagementLabel.Text}，再查找仪表。" : "请核对管理口令并选择仪表后重试。");
            return;
        }
        bool followLookup = action == "list" && (ListDevices.IsKeyboardFocusWithin || ManagementSecret.IsKeyboardFocusWithin);
        long stamp = _order.Advance();
        ClearReading(); Message.Text = "正在核对设备…";
        if (followLookup) Message.Focus();
        _busy = true; ListDevices.IsEnabled = ReadMeter.IsEnabled = OpenReference.IsEnabled = Devices.IsEnabled = ConfigureManagement.IsEnabled = false;
        if (action == "list") { _catalogVerified = false; Devices.ItemsSource = null; }
        _workspaceChanged?.Invoke();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(5000);
        try
        {
            bool reset = await ReadAccessAsync(deadline.Token, stamp);
            if (!_order.Current(stamp) || _lifetime.IsCancellationRequested || reset) return;
            var response = await HostClient.RequestAsync(_pipe, new HostRequest(1, Guid.NewGuid(), "noise.meter.command", 4000, SoundMeter: command), deadline.Token);
            if (!_order.Current(stamp) || _lifetime.IsCancellationRequested) return;
            // A list/read reply belongs to the access context checked before sending it.
            // Even an initial list must be verified again if that context changed in flight.
            if (response.NoiseProtection is not null && ShowAccess(response.NoiseProtection, invalidateOnChange: true)) return;
            Message.Text = CalibrationAccess.Message(response.ErrorCode, response.Message, _access);
            if (response.SoundMeter?.Diagnostic is { } diagnostic)
                Mode.Text = $"阶段 {diagnostic.Stage ?? "未知"} · HID 输入/输出 {diagnostic.InputReportLength?.ToString() ?? "?"}/{diagnostic.OutputReportLength?.ToString() ?? "?"} 字节 · 系统错误 {diagnostic.NativeErrorCode?.ToString() ?? "无"}";
            if (response.Outcome != "Succeeded") return;
            if (action == "list")
            {
                var devices = response.SoundMeter?.Devices ?? [];
                _catalogVerified = true;
                if (_workspaceChanged is not null)
                {
                    var duplicates = devices.GroupBy(device => device.Name)
                        .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
                    devices = devices.Select(device => duplicates.Contains(device.Name) ? device with
                    {
                        Name = device.Name + " · " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device.Path)))[..8]
                    } : device).ToArray();
                }
                Devices.ItemsSource = devices;
                Message.Text = (_access?.ManagementSource == "School" ? "本班" : "本机") + "管理口令验证通过。" +
                    (devices.Count == 0 ? "未找到仪表。请检查 USB 连接后重新查找。" : $"找到 {devices.Count} 台仪表。请选择要使用的仪表。");
                if (_workspaceChanged is not null)
                {
                    MeterSelection.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (devices.Count == 0)
                    {
                        CredentialsPanel.Visibility = Visibility.Visible;
                        ResetVerification.Visibility = Visibility.Collapsed;
                    }
                    Message.Text = devices.Count > 0 ? $"找到 {devices.Count} 台声级计。请选择一台。" : "没有找到声级计。请检查 USB 连接后重试。";
                }
                if (_previousMeter is { } previous && _workspaceChanged is not null)
                {
                    Devices.SelectedItem = devices.FirstOrDefault(device => device.Path == previous.Path);
                    if (Devices.SelectedItem is null)
                        Message.Text = "未找到上次使用的仪表。请接回后重新查找，或选择其他仪表。原草稿已保留。";
                }
                if (response.SoundMeter?.Devices is { Count: > 0 })
                { CredentialsPanel.Visibility = Visibility.Collapsed; ResetVerification.Visibility = Visibility.Visible; }
            }
            else if (response.SoundMeter?.Reading is { } value)
            {
                _received = Stopwatch.GetTimestamp(); Reading.Text = $"{value.Decibels:F1} dB({value.Weighting})";
                Mode.Text = $"{value.TimeWeighting} · 量程 {value.Range} · MAX {(value.MaximumHold ? "开" : "关")} · 低电量 {(value.LowBattery ? "是" : "否")}\nHID 输入/输出 {value.InputReportLength}/{value.OutputReportLength} 字节 · 查询往返 {value.RoundTripMilliseconds:F0} ms";
                Message.Text = value.Weighting != "A" || value.MaximumHold || value.LowBattery
                    ? "当前为 C 加权、MAX 保持或低电量；不能用于当前 A 加权参考流程。请在仪表上调整后重读。"
                    : "已读取一次，连接已释放。此值未自动填入参考，也不证明它与麦克风采样来自同一时段。";
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { if (!_lifetime.IsCancellationRequested) ClearReading("后台响应未确认，请检查连接后重试；未沿用旧读数。"); }
        finally
        {
            _busy = false;
            if (!_lifetime.IsCancellationRequested) { ListDevices.IsEnabled = Devices.IsEnabled = true; ConfigureManagement.IsEnabled = _access?.ManagementSource != "School"; ReadMeter.IsEnabled = OpenReference.IsEnabled = Devices.SelectedItem is SoundMeterDevice; }
            _workspaceChanged?.Invoke();
            // Only follow the lookup if the teacher hasn't moved on to another control.
            if (followLookup && _order.Current(stamp) && !_lifetime.IsCancellationRequested &&
                Devices.IsVisible && Window.GetWindow(Devices)?.IsActive == true &&
                Message.IsKeyboardFocused)
            {
                Control next = !_catalogVerified ? ManagementSecret : Devices.HasItems ? Devices : ListDevices;
                if (next.IsVisible && next.IsEnabled) next.Focus();
            }
        }
    }
    private async void ListClicked(object sender, RoutedEventArgs e) => await ExecuteAsync("list");
    private async void ReadClicked(object sender, RoutedEventArgs e) => await ExecuteAsync("read");
    private void DeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        var selected = Devices.SelectedItem as SoundMeterDevice;
        ClearReading(_workspaceChanged is not null && selected is not null ? "已选中声级计。下一步可设置采样方式。" : null);
        if (!_busy) ReadMeter.IsEnabled = OpenReference.IsEnabled = selected is not null;
        _workspaceChanged?.Invoke();
    }

    internal Action<NoiseReferenceWindow, SoundMeterDevice>? OpenWorkspaceReference { get; set; }
    private void ReferenceClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || Devices.SelectedItem is not SoundMeterDevice selected) return;
        ClearReading("单次诊断已撤下；同期参考需新建草稿并明确开始采样。");
        var reference = new NoiseReferenceWindow(_pipe, selected.Path) { Owner = WorkspacePanel.DialogOwner(this) };
        ((PasswordBox)reference.FindName("ManagementSecret")).Password = ManagementSecret.Password;
        if (OpenWorkspaceReference is not null && _access is { } verified) reference.UseVerifiedAccess(verified);
        if (OpenWorkspaceReference is { } open) open(reference, selected); else reference.ShowDialog();
    }
    private async void ManagementClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        _busy = true; long stamp = _order.Advance(); ConfigureManagement.IsEnabled = ListDevices.IsEnabled = ReadMeter.IsEnabled = OpenReference.IsEnabled = Devices.IsEnabled = false;
        try
        {
            if (await ManagementEditor.EditAsync(_pipe, MeterScroll, ConfigureManagement)) ResetCredentials();
            if (_lifetime.IsCancellationRequested || !WorkspacePanel.Visible(this)) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(3500);
            await ReadAccessAsync(deadline.Token, stamp);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { if (!_lifetime.IsCancellationRequested) ShowAccess(null); }
        finally
        {
            _busy = false;
            if (!_lifetime.IsCancellationRequested) { ListDevices.IsEnabled = Devices.IsEnabled = true; ConfigureManagement.IsEnabled = _access?.ManagementSource != "School"; ReadMeter.IsEnabled = OpenReference.IsEnabled = Devices.SelectedItem is SoundMeterDevice; }
        }
    }
}
