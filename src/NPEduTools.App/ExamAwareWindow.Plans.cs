using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
    }

    private readonly SemaphoreSlim _planReadSlots = new(2);
    private Func<string, Stream> _openPlanFile = path => new FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    private CancellationTokenSource? _planRead;
    private PlanPreparation? _planPreparation;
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
        _prepared = _workspaceAwaitingStatus ? null : _allowPreparedPlan ? state?.PreparedPlan : FindSelectedPreparation(state);
        bool canChoose = state is { BridgeState: "Connected", CanPresent: true };
        PreparePlanButton.IsEnabled = ready && state?.CanPresent == true;
        PresentPlanButton.IsEnabled = ready && state?.CanPresent == true && _prepared is not null && state?.Player is { Known: true, Sessions.Length: 0 };
        PlanActions.Visibility = canChoose || _planRead is not null ? Visibility.Visible : Visibility.Collapsed;
        CancelPlanReadButton.Visibility = _planRead is not null ? Visibility.Visible : Visibility.Collapsed;
        PresentPlanButton.Visibility = _prepared is null ? Visibility.Collapsed : Visibility.Visible;
        PreparePlanButton.Style = (Style)FindResource(PresentPlanButton.IsEnabled ? "TeacherQuiet" : "TeacherPrimary");
        PresentPlanButton.Style = (Style)FindResource(PresentPlanButton.IsEnabled ? "TeacherPrimary" : "TeacherQuiet");
        PlanReadinessHint.Text = state switch
        {
            null => "后台连接未确认，恢复后需重新核对方案与放映状态。",
            { BridgeState: "UnsupportedVersion" } => "当前软件版本不在支持范围（1.5.2–1.x）。",
            { BridgeState: not "Connected" } => "启动软件并完成桥接配对后，即可校验方案。",
            { CanPresent: false } => "需要桥接 0.4.0 及以上，并授权放映与状态读取。",
            _ => "已有放映不会被替换。"
        };
        PlanOperationText.Text = _planFeedback ?? DescribeSelectedPreparation(state);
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
                        : player.Sessions.Length == 0 ? "实时放映状态：当前没有活动放映会话。"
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
        if (_planPreparation is not { } selection) return _workspaceAwaitingStatus ? "" : state?.PlanOperation?.Message ?? "";
        if (_workspaceAwaitingStatus || state is null)
            return "校验回执待核对，恢复连接后按原请求查询。";
        if (state.Revision != selection.Revision) return "连接配置已变化，请重新选择并校验方案。";
        if (state.BridgeState != "Connected") return "校验回执待核对，恢复连接后按原请求查询。";
        if (state.PlanOperation is { } operation && operation.RequestId == selection.RequestId)
        {
            if (operation.State != "Prepared" || _prepared is not null) return operation.Message;
            if (state is { BridgeState: "Connected", CanPresent: true, PreparedPlan: not null })
                return "校验回执与本次文件不匹配，请重新选择并校验方案。";
            return "本次校验已失效，请重新选择并校验方案。";
        }
        return selection.Confirmed ? "本次校验已失效，请重新选择并校验方案。" :
            "校验回执待核对，暂未找到本次请求。可重新选择方案。";
    }

    private async void PreparePlanClicked(object sender, RoutedEventArgs e)
    {
        if (!PreparePlanButton.IsEnabled) return;
        var dialog = new OpenFileDialog { Title = "选择 ExamAware 考试方案", Filter = "考试方案 JSON|*.json|所有文件|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(WorkspacePanel.DialogOwner(this)) != true) return;
        await PrepareSelectedPlanAsync(dialog.FileName);
    }

    internal async Task PrepareSelectedPlanAsync(string path)
    {
        if (_closing || !PreparePlanButton.IsEnabled) return;
        CancelPlanRead(render: false);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        long revision = _revision;
        _planRead = read;
        _allowPreparedPlan = false;
        _planPreparation = null;
        PlanFileText.Text = "本次选择：" + Path.GetFileName(path);
        _planFeedback = "正在后台读取方案…";
        Render(_state);
        try
        {
            var (input, hash) = await ReadSelectedPlanAsync(path, read.Token);
            if (_closing || !ReferenceEquals(_planRead, read)) return;
            if (!PreparePlanButton.IsEnabled || _revision != revision)
            {
                _planFeedback = "读取期间连接状态或配置已变化，请核对后重新选择方案。";
                return;
            }
            _planRead = null;
            await SubmitSelectedPlanAsync(input, new(Guid.NewGuid(), revision, hash));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or DecoderFallbackException)
        {
            if (!_closing && ReferenceEquals(_planRead, read))
                _planFeedback = "无法读取方案：请使用 UTF-8 JSON，文件不超过 24 KiB；特殊字符过多时请缩短提示语后重试。";
        }
        catch (TimeoutException)
        {
            if (!_closing && ReferenceEquals(_planRead, read))
                _planFeedback = "先前的文件读取仍在等待，请检查共享目录后重新选择方案。";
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

    private async Task<(ExamAwarePlanInput Input, string Sha256)> ReadSelectedPlanAsync(string path, CancellationToken token)
    {
        var open = _openPlanFile;
        // Windows may keep a synchronous SMB open blocked after the selection is canceled.
        // Reserve one extra slot for a replacement without allowing unbounded blocked opens.
        if (!await _planReadSlots.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false))
            throw new TimeoutException();
        try
        {
            return await Task.Run(async () =>
            {
                byte[] buffer = new byte[ExamAwarePlanContract.MaxBytes + 1];
                using var stream = open(path);
                token.ThrowIfCancellationRequested();
                int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
                if (count > ExamAwarePlanContract.MaxBytes) throw new InvalidDataException();
                var input = new ExamAwarePlanInput("prepare", Convert.ToBase64String(buffer, 0, count));
                if (!ExamAwarePlanContract.Valid(input)) throw new InvalidDataException();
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
        _planFeedback = "已取消读取，可重新选择方案。";
        if (render && !_closing) Render(_state);
    }

    private void CancelPlanReadClicked(object sender, RoutedEventArgs e)
    {
        CancelPlanRead();
        if (PreparePlanButton.IsEnabled) PreparePlanButton.Focus();
    }

    private async Task SubmitSelectedPlanAsync(ExamAwarePlanInput input, PlanPreparation selection)
    {
        _planPreparation = selection;
        _generation++;
        _busy = true;
        _planFeedback = "正在提交校验，等待后台回执…";
        Render(_state);
        try
        {
            var response = await RequestAsync("examaware.plan", expectedRevision: selection.Revision, plan: input,
                requestId: selection.RequestId);
            if (_closing) return;
            _protocolMismatch = false;
            if (response.Outcome != "Accepted") _planPreparation = null;
            _planFeedback = response.Outcome == "Accepted" ? null : response.Message;
            Render(response.ExamAware);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (_closing) return;
            _protocolMismatch = ex is InvalidDataException or JsonException;
            _planFeedback = null;
            Render(null);
        }
        finally
        {
            _busy = false;
            if (!_closing) Render(_state);
        }
    }
}
