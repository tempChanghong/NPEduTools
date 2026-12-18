using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class WorkspaceVerification : UserControl
{
    private sealed record Verification(string Pipe, HostRequest Target, NoiseProtectionState State, string Mode,
        bool TimedExit, TaskCompletionSource<Guid?> Result);
    private Verification? _verification;
    internal bool Submitting { get; private set; }
    private bool TimedExit => _verification?.TimedExit == true;

    public WorkspaceVerification()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Cancel(); };
    }

    internal async Task<Guid?> VerifyAsync(FrameworkElement? overview, string pipe, HostRequest target,
        NoiseProtectionState state, string mode, string action, string label, string? detail = null, bool timedExit = false)
    {
        if (_verification is not null || overview is { IsVisible: false }) return null;
        var verification = new Verification(pipe, target, state, mode, timedExit, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _verification = verification;
        CancelManagement.Visibility = timedExit ? Visibility.Collapsed : Visibility.Visible;
        ManagementHeading.Text = action + " · 管理验证";
        ManagementTarget.Text = label;
        TargetDetail.Text = detail;
        TargetDetail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
        PolicyHint.Text = target.Capability == "npep.command" ? "本场定时监测正在运行。验证仅用于本次操作，取消后学校互联和监测保持原状。" :
            mode == "either" && !state.Configured ? "本班口令尚未就绪，请使用教师 U 盘。" : ClassroomActionAccess.Describe(mode);
        ManagementLabel.Text = mode == "default" ? CalibrationAccess.Label(state) : "本班管理口令";
        SubmitManagement.Content = target switch
        {
            { Capability: "host.stop" } => "验证并退出后台",
            { Capability: "classroom.restore" } => "验证并恢复",
            { Capability: "classroom.retry" } => "验证并重试",
            { ClassroomMode.SwitchRunning: true } => "验证并即时切换",
            { Capability: "classroom.set" } => "验证并应用设置",
            { Recording.Action: "start" } => "验证并开始录制",
            { Noise.Action: "stop" } => "验证并停止本场",
            { ManualStudy.StartUtc: not null } => "验证并保存预约",
            { ManualStudy.Action: "start" } => "验证并开始自习",
            _ => "验证并继续"
        };
        UsbInstructions.Text = target switch
        {
            { Capability: "host.stop" } => "请保持教师 U 盘连接，等后台退出后再拔出。",
            { Capability: "classroom.set" or "classroom.retry" or "classroom.restore" } =>
                "请保持教师 U 盘连接，等课堂模式操作完成后再拔出。",
            { Recording.Action: "start" } => "开始录制后即可拔出教师 U 盘，无需等到录制结束。",
            { ManualStudy.StartUtc: not null } => "预约受理后即可拔出教师 U 盘，无需等到自习开始。",
            _ => "请插入本班已登记的教师 U 盘，操作完成后再拔出。"
        };
        FactorChoices.Visibility = mode == "either" ? Visibility.Visible : Visibility.Collapsed;
        PasswordChoice.IsEnabled = state.Configured;
        PasswordChoice.IsChecked = mode == "either" && state.Configured;
        UsbChoice.IsChecked = mode == "either" && !state.Configured;
        UpdateFactors();
        SetSubmitting(false);
        if (overview is not null) overview.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        try
        {
            VerificationScroll.ScrollToTop();
            UpdateLayout();
            if (PasswordFields.IsVisible) ManagementPassword.Focus();
            else if (timedExit) SubmitManagement.Focus();
            else CancelManagement.Focus();
            BringIntoView();
            return await verification.Result.Task;
        }
        finally
        {
            _verification = null;
            SetSubmitting(false);
            ManagementPassword.Clear();
            Visibility = Visibility.Collapsed;
            if (overview is not null) overview.Visibility = Visibility.Visible;
        }
    }

    private bool UsbOnly => _verification?.Mode == "usb" || _verification?.Mode == "either" && UsbChoice.IsChecked == true;

    private void UpdateFactors()
    {
        ManagementError.Text = "";
        ManagementPassword.Clear();
        PasswordFields.Visibility = UsbOnly ? Visibility.Collapsed : Visibility.Visible;
        UsbHint.Visibility = UsbOnly || _verification?.Mode == "both" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FactorChanged(object sender, RoutedEventArgs e) => UpdateFactors();

    private void SetSubmitting(bool busy)
    {
        Submitting = busy;
        SubmitManagement.IsEnabled = ManagementPassword.IsEnabled = FactorChoices.IsEnabled = !busy;
        ManagementProgress.Text = busy ? "正在核对验证信息…" : "";
        ManagementProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) ManagementError.Text = "";
    }

    internal void Cancel()
    {
        ManagementPassword.Clear();
        _verification?.Result.TrySetResult(null);
    }

    private void ManagementKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ManagementPassword.IsKeyboardFocused &&
            _verification?.Target is { ManualStudy.Action: "start" } or { Recording.Action: "start" } or { Capability: "host.stop" })
        {
            e.Handled = true;
            if (!e.IsRepeat) SubmitManagementClicked(sender, e);
            return;
        }
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (!TimedExit) Cancel();
    }

    private void CancelManagementClicked(object sender, RoutedEventArgs e)
    {
        if (!TimedExit) Cancel();
    }

    private async void SubmitManagementClicked(object sender, RoutedEventArgs e)
    {
        if (_verification is not { } verification || !SubmitManagement.IsEnabled || !IsVisible) return;
        bool Current() => ReferenceEquals(_verification, verification) && !verification.Result.Task.IsCompleted;
        if (!Current()) return;
        var command = ClassroomActionAccess.AuthorizeCommand(verification.State, verification.Target,
            verification.Mode, UsbOnly ? null : ManagementPassword.Password);
        ManagementPassword.Clear();
        // During a timed exit the Host must observe every attempt, even malformed input.
        if (!TimedExit && (!NoiseManagementContract.Valid(command) || !UsbOnly && !NoiseManagementContract.SecretValid(command.Secret)))
        {
            ManagementError.Text = "请输入 8 至 128 位管理口令，不含控制字符。";
            ManagementPassword.Focus();
            return;
        }
        SetSubmitting(true);
        try
        {
            var reply = await NoiseManagementDialog.Request(verification.Pipe,
                new(Protocol.Version, Guid.NewGuid(), "noise.management.command", NoiseManagement: command));
            if (!Current()) return;
            // A wrong password ends a timed attempt. Never re-enable submission while waiting for its status.
            if (TimedExit && reply.ErrorCode is "MANAGEMENT_SECRET_INVALID" or "InvalidNoiseManagementCommand")
                IsEnabled = false;
            if (ClassroomActionAccess.Ticket(reply, verification.State) is { } ticket)
                verification.Result.TrySetResult(ticket);
            else if (reply.Outcome == "Succeeded")
                ManagementError.Text = TimedExit ? "验证结果与本次退出不符，正在核对后台状态。" : "验证结果与原会话不符，请取消后重新核对。";
            else
                ManagementError.Text = reply.ErrorCode switch
                {
                    "CLASSROOM_USB_REQUIRED" => "未检测到本班获准的教师 U 盘。请插入正确的 U 盘再验证。",
                    "CLASSROOM_ACTION_DENIED" => ClassroomActionAccess.Describe("deny"),
                    "CLASSROOM_POLICY_CHANGED" when TimedExit => "学校策略已变化，正在核对本次退出状态。",
                    "CLASSROOM_POLICY_CHANGED" => "学校策略已变化，请取消后重新核对。",
                    "MANAGEMENT_SECRET_INVALID" or "InvalidNoiseManagementCommand" when TimedExit =>
                        "口令未通过，正在核对本次退出状态。",
                    _ when verification.Target.Capability == "host.stop" => reply.Message,
                    _ => CalibrationAccess.Message(reply.ErrorCode, reply.Message, verification.State)
                };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (Current()) ManagementError.Text = "未收到验证结果，未继续操作。请检查后台连接。";
        }
        finally
        {
            if (Current())
            {
                SetSubmitting(false);
                if (!UsbOnly) ManagementPassword.Focus();
                else if (TimedExit) SubmitManagement.Focus();
                else CancelManagement.Focus();
            }
        }
    }
}
