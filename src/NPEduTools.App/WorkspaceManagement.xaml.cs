using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class WorkspaceManagement : UserControl
{
    private sealed class Edit(string pipe, CancellationTokenSource reads)
    {
        internal string Pipe { get; } = pipe;
        internal CancellationTokenSource Reads { get; } = reads;
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal NoiseProtectionState? Original { get; set; }
        internal bool Submitted { get; set; }
    }
    private Edit? _edit;

    public WorkspaceManagement()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Dismiss(); };
    }

    private static async Task<HostResponse> ReadAsync(Edit edit)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(edit.Reads.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await HostClient.RequestAsync(edit.Pipe, "noise.management.status", deadline.Token);
    }

    private bool Current(Edit edit) => ReferenceEquals(edit, _edit) && !edit.Done.Task.IsCompleted && IsVisible;

    // A dispatched write can take effect even if its receipt never arrives.
    internal async Task<bool> EditAsync(string pipe, FrameworkElement overview, Button source)
    {
        if (_edit is not null || overview.Visibility != Visibility.Visible) return false;
        using var reads = new CancellationTokenSource();
        var edit = _edit = new Edit(pipe, reads);
        Heading.Text = "本机管理口令";
        Hint.Text = "正在核对口令来源…";
        Fields.Visibility = Save.Visibility = Feedback.Visibility = Visibility.Collapsed;
        Back.Content = "返回";
        Back.IsEnabled = true;
        overview.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        EditorScroll.ScrollToTop();
        Back.Focus();
        try
        {
            var reply = await ReadAsync(edit);
            if (!Current(edit)) return false;
            if (reply is not { Outcome: "Succeeded", NoiseProtection: { } state })
                Finish("无法读取管理设置，请检查后台连接后重试。");
            else if (Blocked(state) is { } message)
                Finish(message);
            else
            {
                edit.Original = state;
                Heading.Text = state.Configured ? "修改本机管理口令" : "设置本机管理口令";
                Hint.Text = "用于本机监测管理和校准。请勿使用学校 PIN 或 Windows 密码。请输入 8–128 个字符，不含控制字符。";
                CurrentField.Visibility = state.Configured ? Visibility.Visible : Visibility.Collapsed;
                Fields.Visibility = Save.Visibility = Visibility.Visible;
                Fields.IsEnabled = Save.IsEnabled = true;
                Back.Content = "取消";
                UpdateLayout();
                (state.Configured ? CurrentSecret : NewSecret).Focus();
            }
            await edit.Done.Task;
            return edit.Submitted;
        }
        catch (OperationCanceledException) when (reads.IsCancellationRequested) { return false; }
        finally
        {
            bool restore = IsVisible;
            _edit = null;
            ClearSecrets();
            Visibility = Visibility.Collapsed;
            overview.Visibility = Visibility.Visible;
            if (restore) _ = Dispatcher.InvokeAsync(() =>
            {
                if (_edit is null && source.IsVisible && source.IsEnabled)
                {
                    source.Focus();
                    source.BringIntoView();
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private static string? Blocked(NoiseProtectionState state) => state switch
    {
        { ManagementSource: "School" } => CalibrationAccess.Hint(state) + " 请联系学校管理员在 NPEduConsole 中修改。",
        { ManagementSource: not "Local" } or { ErrorCode: not null } => "口令来源或设置暂不可用，请联系管理员。",
        { Protected: true, Configured: false } => "定时监测期间不能首次设置本机管理口令。请在本场监测结束后再设置。",
        _ => null
    };

    private void ClearSecrets()
    {
        CurrentSecret.Clear();
        NewSecret.Clear();
        ConfirmSecret.Clear();
    }

    private void Dismiss()
    {
        ClearSecrets();
        if (_edit is { } edit)
        {
            edit.Done.TrySetResult();
            edit.Reads.Cancel();
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (Back.IsEnabled) Dismiss();
    }

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (Back.IsEnabled) Dismiss();
    }

    private void Finish(string message, bool saved = false)
    {
        ClearSecrets();
        Fields.Visibility = Save.Visibility = Feedback.Visibility = Visibility.Collapsed;
        Heading.Text = saved ? "本机管理口令已保存" : "管理口令";
        Hint.Text = message;
        Back.Content = "返回";
        Back.IsEnabled = true;
        Back.Focus();
        EditorScroll.ScrollToTop();
    }

    private void ShowError(string message, PasswordBox focus)
    {
        Fields.IsEnabled = Save.IsEnabled = Back.IsEnabled = true;
        Feedback.SetResourceReference(ForegroundProperty, "TeacherErrorBrush");
        Feedback.Text = message;
        Feedback.Visibility = Visibility.Visible;
        focus.Focus();
        Feedback.BringIntoView();
    }

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (_edit is not { Original: { } original } edit || !Current(edit) || !Save.IsVisible || !Save.IsEnabled) return;
        if (original.Configured && !NoiseManagementContract.SecretValid(CurrentSecret.Password))
        {
            ShowError("请填写有效的原管理口令。", CurrentSecret);
            return;
        }
        if (!NoiseManagementContract.SecretValid(NewSecret.Password))
        {
            ShowError("新口令需要 8–128 个字符，不含控制字符。", NewSecret);
            return;
        }
        if (NewSecret.Password != ConfirmSecret.Password)
        {
            ConfirmSecret.Clear();
            ShowError("两次输入的新口令不一致，请再次输入。", ConfirmSecret);
            return;
        }

        Fields.IsEnabled = Save.IsEnabled = false;
        Feedback.SetResourceReference(ForegroundProperty, "TeacherMutedBrush");
        Feedback.Text = "正在核对管理设置…";
        Feedback.Visibility = Visibility.Visible;
        bool sent = false;
        try
        {
            var latest = await ReadAsync(edit);
            if (!Current(edit)) return;
            if (latest is not { Outcome: "Succeeded", NoiseProtection: { } state } || Blocked(state) is not null ||
                CalibrationAccess.Identity(original) != CalibrationAccess.Identity(state) ||
                original.Protected != state.Protected || original.SessionId != state.SessionId)
            {
                Finish("管理设置或监测状态已变化，或无法核实。本次未提交，请返回后重新核对。");
                return;
            }

            var command = new NoiseManagementCommand("configure", state.Configured ? CurrentSecret.Password : null, NewSecret.Password);
            ClearSecrets();
            Back.IsEnabled = false;
            Feedback.Text = "正在保存口令…";
            sent = edit.Submitted = true;
            var reply = await NoiseManagementDialog.Request(edit.Pipe,
                new(Protocol.Version, Guid.NewGuid(), "noise.management.command", NoiseManagement: command));
            if (!Current(edit)) return;
            if (reply is { Outcome: "Succeeded", NoiseProtection: { Configured: true, ManagementSource: "Local", ErrorCode: null } result } &&
                result.InstanceId == state.InstanceId)
                Finish("下次验证请使用新口令。", saved: true);
            else if (state.Configured && reply is { Outcome: "Rejected", ErrorCode: "MANAGEMENT_SECRET_INVALID" })
                ShowError("原管理口令不正确，请重新输入。", CurrentSecret);
            else if (reply.Outcome == "Rejected") Finish(reply.Message);
            else Finish(Unconfirmed);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            TimeoutException or OperationCanceledException or JsonException)
        {
            if (Current(edit)) Finish(sent ? Unconfirmed : "无法核对后台状态，未提交新口令。请返回后重新检查。");
        }
    }

    private const string Unconfirmed = "保存结果待确认。请先在校准页用新口令验证，确认前请勿重复保存。";
}
