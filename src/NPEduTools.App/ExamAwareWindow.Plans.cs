using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ExamAwareWindow
{
    private sealed record PlanPreparation(Guid RequestId, long Revision, string Sha256)
    {
        public bool Confirmed { get; set; }
        public int UnmatchedPolls { get; set; }

        public void ObservePoll(ExamAwareStatus? status)
        {
            if (!Confirmed && status is { BridgeState: "Connected", CanPresent: true } && status.Revision == Revision &&
                status.PlanOperation?.State != "Sending" && status.PlanOperation?.RequestId != RequestId)
                UnmatchedPolls = Math.Min(3, UnmatchedPolls + 1);
            else UnmatchedPolls = 0;
        }
    }

    private sealed record SelectedPlanFile(string Path, long Revision);
    private SelectedPlanFile? _selectedFile;
    private readonly SemaphoreSlim _planReadSlots = new(2);
    internal TimeSpan PlanReadTimeout { get; set; } = TimeSpan.FromSeconds(10);
    private Func<string, Stream> _openPlanFile = path => new FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    private CancellationTokenSource? _planRead;
    private PlanPreparation? _planPreparation;
    private Guid? _presentationRequestId;
    private string? _planFeedback;
    private ExamAwarePlanSummary? _prepared;
    private bool _allowPreparedPlan = true;

    // Only shorten local timestamps that share a date. Preserve explicit offsets and unknown formats.
    private static string ExamTimeRange(ExamAwarePlanExam exam)
    {
        const string local = "yyyy-MM-dd'T'HH:mm:ss";
        if (DateTime.TryParseExact(exam.Start, local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) &&
            DateTime.TryParseExact(exam.End, local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) &&
            start.Date == end.Date)
            return start.Second == 0 && end.Second == 0
                ? $"{start:yyyy-MM-dd HH:mm} – {end:HH:mm}"
                : $"{start:yyyy-MM-dd HH:mm:ss} – {end:HH:mm:ss}";
        return $"{exam.Start} – {exam.End}";
    }

    private void RenderPlan(ExamAwareStatus? state, bool ready)
    {
        bool canChoose = state is { BridgeState: "Connected", CanPresent: true };
        if (_selectedFile is { } file && (!canChoose || state!.Revision != file.Revision))
        {
            // A disconnect followed by the same revision must still invalidate a blocked open.
            CancelPlanRead(render: false);
            _planFeedback = null;
            // A lost submission reply can still be reconciled by its exact read-only status.
            if (state is not null && state.Revision != file.Revision || _planPreparation is { Confirmed: true })
                _planPreparation = null;
            _presentationRequestId = null;
        }
        _prepared = _workspaceAwaitingStatus ? null : _allowPreparedPlan ? state?.PreparedPlan : FindSelectedPreparation(state);
        if (!_workspaceAwaitingStatus && _prepared is null && _planPreparation is { Confirmed: true })
            _planPreparation = null;
        bool retry = _selectedFile is not null && _planRead is null && _prepared is null && !_busy &&
            state?.PlanOperation?.State != "Sending";
        PreparePlanButton.IsEnabled = ready && state?.CanPresent == true;
        PresentPlanButton.IsEnabled = ready && state?.CanPresent == true && _prepared is not null && state?.Player is { Known: true, Sessions.Length: 0 };
        PlanActions.Visibility = canChoose || _selectedFile is not null ? Visibility.Visible : Visibility.Collapsed;
        RetryPlanButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        RetryPlanButton.IsEnabled = retry && PreparePlanButton.IsEnabled;
        PreparePlanButton.Content = _selectedFile is null ? "选择并校验方案…" : "重新选择方案…";
        CancelPlanReadButton.Visibility = _planRead is not null ? Visibility.Visible : Visibility.Collapsed;
        PresentPlanButton.Visibility = _prepared is null ? Visibility.Collapsed : Visibility.Visible;
        PreparePlanButton.Style = (Style)FindResource(PresentPlanButton.IsEnabled || retry || _planRead is not null ? "TeacherQuiet" : "TeacherPrimary");
        PresentPlanButton.Style = (Style)FindResource(PresentPlanButton.IsEnabled ? "TeacherPrimary" : "TeacherQuiet");
        PlanReadinessHint.Text = state switch
        {
            null => "后台连接未确认，恢复后需重新核对方案与放映状态。",
            { BridgeState: "UnsupportedVersion" } => "当前软件版本不在支持范围（1.5.2–1.x）。",
            { BridgeState: not "Connected" } => "启动软件并完成桥接配对后，即可校验方案。",
            { CanPresent: false } => "需要桥接 0.4.0 及以上，并授权放映与状态读取。",
            { Player: { Known: true, Sessions.Length: 0 } } => "",
            _ => "已有放映不会被替换。"
        };
        PlanReadinessHint.Visibility = StepVisibility(PlanReadinessHint.Text.Length > 0);
        PlanOperationText.Text = _planFeedback ?? DescribeSelectedPreparation(state);
        PlanOperationText.SetResourceReference(ForegroundProperty,
            retry && canChoose ? "TeacherWarningBrush" : "TeacherMutedBrush");
        PlanSummaryBox.Visibility = _selectedFile is null || _prepared is not null ? Visibility.Visible : Visibility.Collapsed;
        PlanOperationText.Visibility = string.IsNullOrEmpty(PlanOperationText.Text) ? Visibility.Collapsed : Visibility.Visible;
        PlanIdentityText.Text = _prepared is { } identity ? "文件 SHA-256：" + identity.Sha256 : "";
        PlanSummaryText.Text = _prepared is { } p
            ? $"{p.ExamName} · {p.Exams.Length} 场考试\n" + string.Join("\n", p.Exams.Select(x => $"{x.Name}　{ExamTimeRange(x)}　提前 {x.AlertTime} 分钟提醒")) +
              (string.IsNullOrWhiteSpace(p.Message) ? "" : "\n提示语：" + p.Message)
            : state is null ? "方案状态未知，暂不能开始放映。" : "尚无可启动的已校验方案。启动后或连接变化后，需要重新校验。";
        PlayerStateText.Text = state is null
            ? "实时放映状态：未知（后台连接未确认）"
            : state.BridgeState == "UnsupportedVersion"
                ? "实时放映状态：未知（版本不匹配，未读取）"
                : state.BridgeState != "Connected"
                    ? "实时放映状态：未知（桥接未连接）"
                    : state.Player is not { Known: true } player
                        ? "实时放映状态：未知（断线或无读取权限）"
                        : player.Sessions.Length == 0 ? "当前没有正在放映的考试。"
                        : "实时放映状态：\n" + string.Join("\n", player.Sessions.Select(x => $"{x.ExamName} · " + (x.State switch {
                            "preparing" => "准备中", "opening" => "窗口已创建，等待就绪", "ready" => "已就绪", "closing" => "正在关闭", _ => "未知"
                        })));
        if (state?.BridgeState == "Connected" && state.Player is { Known: true, LastSession: { } last })
            PlayerStateText.Text += "\n本次会话：" + last.Id + " · " + (last.State switch {
                "ready" => "已就绪", "opening" => "等待就绪", "preparing" => "准备中", "closing" => "正在关闭", "closed" => "已关闭", "failed" => "放映失败，请检查 ExamAware", _ => "未知"
            });
    }

    private ExamAwarePlanSummary? FindSelectedPreparation(ExamAwareStatus? state)
    {
        if (_planPreparation is not { } selection || state is not { BridgeState: "Connected", CanPresent: true,
                PreparedPlan: { } prepared, PlanOperation: { State: "Prepared" } operation } ||
            state.Revision != selection.Revision || operation.RequestId != selection.RequestId ||
            !string.Equals(prepared.Sha256, selection.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        selection.Confirmed = true;
        return prepared;
    }

    private string DescribeSelectedPreparation(ExamAwareStatus? state)
    {
        if (_selectedFile is { } file && _planPreparation is null)
        {
            if (_workspaceAwaitingStatus || state is not { BridgeState: "Connected" })
                return "连接恢复后，请重新校验所选文件。";
            if (!state.CanPresent) return "获得放映权限后，请重新校验所选文件。";
            if (state.PlanOperation is { } presentation && presentation.RequestId == _presentationRequestId)
                return presentation.Message;
            return state.Revision != file.Revision ? "连接配置已变化，请重新校验所选文件。" : "请重新校验所选文件。";
        }
        if (_planPreparation is not { } selection) return _workspaceAwaitingStatus ? "" : state?.PlanOperation?.Message ?? "";
        if (_workspaceAwaitingStatus || state is null)
            return "校验回执待核对，恢复连接后按原请求查询。";
        if (state.BridgeState != "Connected" || !state.CanPresent) return "校验结果待核对。";
        if (state.PlanOperation is { } operation && operation.RequestId == selection.RequestId)
        {
            if (operation.State != "Prepared" || _prepared is not null) return operation.Message;
            if (state is { BridgeState: "Connected", CanPresent: true, PreparedPlan: not null })
                return "校验回执与本次文件不匹配，请重新校验方案。";
            return "本次校验已失效，请重新校验方案。";
        }
        return selection.UnmatchedPolls >= 3
            ? "未查到本次校验结果。请重新读取并校验方案。"
            : "校验结果待核对，正在查询本次请求。";
    }

    private async void PreparePlanClicked(object sender, RoutedEventArgs e)
    {
        if (!PreparePlanButton.IsEnabled) return;
        var dialog = new OpenFileDialog { Title = "选择 ExamAware 考试方案", Filter = "考试方案 JSON|*.json|所有文件|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(WorkspacePanel.DialogOwner(this)) != true) return;
        await PrepareSelectedPlanAsync(dialog.FileName);
    }

    private async void RetryPlanClicked(object sender, RoutedEventArgs e)
    {
        if (RetryPlanButton.IsEnabled && _selectedFile is { } file)
            await PrepareSelectedPlanAsync(file.Path);
    }

    internal async Task PrepareSelectedPlanAsync(string path)
    {
        if (_closing || !PreparePlanButton.IsEnabled) return;
        CancelPlanRead(render: false);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var file = new SelectedPlanFile(path, _revision);
        _selectedFile = file;
        _presentationRequestId = null;
        _planRead = read;
        _allowPreparedPlan = false;
        _planPreparation = null;
        PlanFileText.Text = Path.GetFileName(path);
        System.Windows.Automation.AutomationProperties.SetName(RetryPlanButton, "重新读取并校验 " + PlanFileText.Text);
        _planFeedback = "正在读取方案…";
        Render(_state);
        try
        {
            var (input, hash) = await ReadSelectedPlanAsync(path, read.Token).WaitAsync(PlanReadTimeout, read.Token);
            if (_closing || !ReferenceEquals(_planRead, read)) return;
            if (!PreparePlanButton.IsEnabled || _revision != file.Revision || !ReferenceEquals(_selectedFile, file))
            {
                _planFeedback = "读取期间连接状态已变化，请重新校验。";
                return;
            }
            _planRead = null;
            await SubmitSelectedPlanAsync(input, new(Guid.NewGuid(), file.Revision, hash));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            if (_closing || !ReferenceEquals(_planRead, read)) return;
            if (ex is TimeoutException) read.Cancel();
            _planFeedback = DescribeReadFailure(ex);
        }
        finally
        {
            if (ReferenceEquals(_planRead, read))
            {
                _planRead = null;
                if (!_closing) Render(_state);
            }
        }
    }

    private static string DescribeReadFailure(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException =>
            "找不到文件。请检查文件是否已移动，或重新选择方案。",
        UnauthorizedAccessException or System.Security.SecurityException => "没有读取权限。请选择有权访问的文件。",
        IOException io when io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) => "文件正在使用中。请先关闭占用它的程序。",
        IOException io when io.HResult is unchecked((int)0x80070079) or unchecked((int)0x800705B4) =>
            "读取超时。请检查文件所在的磁盘或共享文件夹。",
        TimeoutException => "读取超时。请检查文件所在的磁盘或共享文件夹。",
        OperationCanceledException => "已取消读取。",
        InvalidDataException invalid => invalid.Message,
        PathTooLongException or NotSupportedException or ArgumentException => "文件路径不可用。请换个位置保存后重新选择。",
        _ => "无法读取文件。请检查文件所在的位置是否可用。"
    };

    private async Task<(ExamAwarePlanInput Input, string Sha256)> ReadSelectedPlanAsync(string path, CancellationToken token)
    {
        var open = _openPlanFile;
        // Windows may keep a synchronous SMB open blocked after the selection is canceled.
        // Reserve one extra slot for a replacement without allowing unbounded blocked opens.
        // The caller's deadline covers waiting for a slot, synchronous open and reading.
        await _planReadSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                byte[] buffer = new byte[ExamAwarePlanContract.MaxBytes + 1];
                using var stream = open(path);
                token.ThrowIfCancellationRequested();
                int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (count == 0) throw new InvalidDataException("文件是空的。请选择已保存的考试方案。");
                if (count > ExamAwarePlanContract.MaxBytes) throw new InvalidDataException("文件超过 24 KiB。请缩小文件后再校验。");
                var input = new ExamAwarePlanInput("prepare", Convert.ToBase64String(buffer, 0, count));
                if (ExamAwarePlanContract.CheckPreparation(input) is { } problem)
                    throw new InvalidDataException(problem switch
                    {
                        ExamAwarePlanProblem.InvalidEncoding => "文件编码不是 UTF-8。请另存为 UTF-8 后再校验。",
                        ExamAwarePlanProblem.FrameTooLarge => "方案内容超出传输限制。请缩短提示语或减少特殊字符。",
                        _ => "方案格式不正确。请检查 JSON 内容，或从考试看板重新导出。"
                    });
                return (input, Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, count))));
            }, token).ConfigureAwait(false);
        }
        finally { _planReadSlots.Release(); }
    }

    private void CancelPlanRead(bool render = true)
    {
        if (_planRead is not { } read) return;
        _planRead = null;
        read.Cancel();
        _planFeedback = "已取消读取。";
        if (render && !_closing) Render(_state);
    }

    private void CancelPlanReadClicked(object sender, RoutedEventArgs e)
    {
        CancelPlanRead();
        if (RetryPlanButton.IsEnabled) RetryPlanButton.Focus();
        else if (PreparePlanButton.IsEnabled) PreparePlanButton.Focus();
    }

    private async Task SubmitSelectedPlanAsync(ExamAwarePlanInput input, PlanPreparation selection)
    {
        _planPreparation = selection;
        long generation = ++_generation;
        _busy = true;
        _planFeedback = "正在提交校验，等待后台回执…";
        Render(_state);
        try
        {
            var response = await RequestAsync("examaware.plan", expectedRevision: selection.Revision, plan: input,
                requestId: selection.RequestId);
            if (_closing || generation != _generation || !ReferenceEquals(_planPreparation, selection)) return;
            _protocolMismatch = false;
            if (response.Outcome != "Accepted") _planPreparation = null;
            _planFeedback = response.Outcome == "Accepted" ? null : response.Message;
            Render(response.ExamAware);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (_closing || generation != _generation || !ReferenceEquals(_planPreparation, selection)) return;
            _protocolMismatch = ex is InvalidDataException or JsonException;
            _planFeedback = null;
            Render(null);
        }
        finally
        {
            // The busy gate excludes further submissions even during navigation. Release it
            // here so a reopened page can poll for the original request without replaying it.
            if (generation != _generation && ReferenceEquals(_planPreparation, selection)) _planFeedback = null;
            _busy = false;
            if (!_closing) Render(_state);
        }
    }
}
