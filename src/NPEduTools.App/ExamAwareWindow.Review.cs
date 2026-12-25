using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ExamAwareWindow
{
    private sealed record ExamReview(Button Source, ExamAwareStatus State, string Capability,
        bool? AutoStart = null, ExamAwarePlanSummary? Plan = null);

    private ExamReview? _review;

    private void UpdateSectionSummaries(ExamAwareStatus? state)
    {
        bool connected = !_workspaceAwaitingStatus && state?.BridgeState == "Connected";
        StartupSummaryLabel.Text = !connected ? "待核实" : state!.AutoStartChange?.State == "Sending" ? "正在设置" :
            state.AutoStartRegistered switch { true => "已登记", false => "未登记", _ => "待核实" };
        PlanSummaryLabel.Text = !connected ? "等待连接" : _planRead is not null ? "正在读取方案" :
            state!.PlanOperation?.State == "Sending" ? "等待回执" :
            state.Player is { Known: true, Sessions.Length: > 0 } player ? $"已有 {player.Sessions.Length} 个放映会话" :
            !state.CanPresent ? "放映权限不可用" :
            state.Player is not { Known: true } ? "放映状态待核实" :
            _prepared is { } plan ? $"已校验 · {plan.ExamName} · {plan.Exams.Length} 场" :
            _selectedFile is not null ? "待校验" : "待选择方案";
        PlanSummaryLabel.ToolTip = PlanSummaryLabel.Text;
    }

    private void EnableAutoStartClicked(object sender, RoutedEventArgs e) => BeginReview(EnableAutoStartButton, "examaware.autostart.set", true);
    private void DisableAutoStartClicked(object sender, RoutedEventArgs e) => BeginReview(DisableAutoStartButton, "examaware.autostart.set", false);
    private void QuitClicked(object sender, RoutedEventArgs e) => BeginReview(QuitButton, "examaware.quit");
    private void ResetPairingClicked(object sender, RoutedEventArgs e) => BeginReview(ResetPairingButton, "examaware.pairing.reset");
    private void PresentPlanClicked(object sender, RoutedEventArgs e)
    {
        if (_prepared is { } plan) BeginReview(PresentPlanButton, "examaware.plan", plan: plan);
    }

    private void BeginReview(Button source, string capability, bool? autoStart = null, ExamAwarePlanSummary? plan = null)
    {
        if (_review is not null || !source.IsVisible || _state is not { } state) return;
        var review = new ExamReview(source, state, capability, autoStart, plan);
        if (!ReviewCurrent(review)) return;

        ReviewTarget.Text = state.ExecutablePath ?? "ExamAware2";
        ReviewExams.ItemsSource = plan?.Exams.Select(exam => new { exam.Name, TimeRange = ExamTimeRange(exam), exam.AlertTime });
        switch (capability)
        {
            case "examaware.plan" when plan is not null:
                ReviewScope.Text = $"已校验方案 · {plan.Exams.Length} 场考试";
                ReviewTitle.Text = "开始考试放映";
                ReviewTarget.Text = plan.ExamName;
                ReviewDetails.Text = string.IsNullOrWhiteSpace(plan.Message) ? "已有放映不会被替换。" : $"放映提示语「{plan.Message}」";
                ReviewNotice.Text = "将使用刚才校验的内容。文件若有修改，请取消并重新校验。";
                ConfirmReviewButton.Content = "确认放映";
                break;
            case "examaware.autostart.set" when autoStart is bool enabled:
                ReviewScope.Text = "当前 Windows 用户";
                ReviewTitle.Text = enabled ? "开启登录自启动" : "关闭登录自启动";
                ReviewDetails.Text = "仅修改上方已保存程序的启动登记，以 ExamAware2 读回的结果为准。";
                ReviewNotice.Text = "任务管理器仍可能禁用该启动项。切换日常与考试环境请使用课堂模式。";
                ConfirmReviewButton.Content = enabled ? "确认开启" : "确认关闭";
                break;
            case "examaware.quit":
                ReviewScope.Text = "连接维护";
                ReviewTitle.Text = "正常退出 ExamAware2";
                ReviewDetails.Text = "将请求考试看板正常退出。如果编辑器仍然打开，退出可能失败。";
                ReviewNotice.Text = "请先保存并关闭所有考试编辑器，结束放映。";
                ConfirmReviewButton.Content = "确认退出";
                break;
            case "examaware.pairing.reset":
                ReviewScope.Text = "连接维护";
                ReviewTitle.Text = "撤销当前配对";
                ReviewDetails.Text = "现有配对文件将立即失效。";
                ReviewNotice.Text = "恢复连接需要重新导出配对文件，并在 ExamAware2 中导入。";
                ConfirmReviewButton.Content = "确认撤销配对";
                break;
            default: return;
        }

        _review = review;
        ExamOverview.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        CancelReviewButton.Focus();
        PageScroll.ScrollToTop();
    }

    // Polls deserialize a new plan each time. Match its immutable identity and the displayed schedule.
    private bool ReviewCurrent(ExamReview review)
    {
        if (_closing || _busy || _workspaceAwaitingStatus || _planRead is not null || !review.Source.IsEnabled ||
            _state is not { } current || current.Revision != review.State.Revision ||
            current.ExecutablePath != review.State.ExecutablePath || current.BridgeState != review.State.BridgeState ||
            current.Port != review.State.Port) return false;
        if (review.AutoStart.HasValue && current.AutoStartRegistered != review.State.AutoStartRegistered) return false;
        if (review.Capability == "examaware.quit" &&
            (current.Player?.Known != review.State.Player?.Known ||
             !(current.Player?.Sessions ?? []).SequenceEqual(review.State.Player?.Sessions ?? []))) return false;
        if (review.Plan is not { } plan) return true;
        return current.CanPresent && current.Player is { Known: true, Sessions.Length: 0 } &&
            current.PlanOperation?.RequestId == review.State.PlanOperation?.RequestId &&
            _prepared is { } prepared && prepared.PreparationId == plan.PreparationId && prepared.Sha256 == plan.Sha256 &&
            prepared.ExamName == plan.ExamName && prepared.Message == plan.Message && prepared.Exams.SequenceEqual(plan.Exams);
    }

    private void ReviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_review is null || e.Key != Key.Escape) return;
        e.Handled = true;
        DismissReview(restoreFocus: true);
    }

    private void DismissReview(bool restoreFocus = false)
    {
        if (_review is not { } review) return;
        _review = null;
        ReviewPanel.Visibility = Visibility.Collapsed;
        ReviewExams.ItemsSource = null;
        ExamOverview.Visibility = Visibility.Visible;
        if (restoreFocus)
        {
            review.Source.Focus();
            review.Source.BringIntoView();
        }
    }

    private void InvalidateReview()
    {
        DismissReview();
        Message.Text = "连接、配置或放映状态已变化，本次操作未提交。请重新确认。";
        PageScroll.ScrollToTop();
    }

    private void CancelReviewClicked(object sender, RoutedEventArgs e) => DismissReview(restoreFocus: true);

    private async void ConfirmReviewClicked(object sender, RoutedEventArgs e)
    {
        if (_review is not { } review || !ReviewPanel.IsVisible) return;
        if (!ReviewCurrent(review)) { InvalidateReview(); return; }
        DismissReview();
        PageScroll.ScrollToTop();
        await RunAsync(review.Capability, autoStartEnabled: review.AutoStart, expectedRevision: review.State.Revision,
            plan: review.Plan is { } plan ? new("start", PreparationId: plan.PreparationId) : null);
    }
}
