using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ClassroomModeWindow
{
    private sealed record ModeReviewRequest(string Capability, string? Target, bool Running, ClassroomModeState State, Button Source);
    private ModeReviewRequest? _review;
    private bool _verificationCancelled;

    // Polling continues during review. A refreshed timestamp alone does not change the proposed operation.
    private bool ReviewCurrent(ModeReviewRequest review) =>
        !_closing && !_sending && !_setupBusy && !_awaitingVerification && review.Source.IsEnabled &&
        SameOperationState(_state, review.State) &&
        (review.Capability != "classroom.set" || review.Running == (SwitchRunning.IsChecked == true));

    private static bool SameOperationState(ClassroomModeState? current, ClassroomModeState original) =>
        current is { Busy: false } && current.Revision == original.Revision &&
        current.Mode == original.Mode && current.Phase == original.Phase &&
        current.AutomaticPaused == original.AutomaticPaused && current.Actual == original.Actual &&
        current.MatchesMode == original.MatchesMode &&
        current.Recovery == original.Recovery && current.Runtime == original.Runtime;

    private void BeginReview(ModeReviewRequest review)
    {
        if (_review is not null || !review.Source.IsVisible || !ReviewCurrent(review)) return;
        _review = review;
        bool daily = review.Target == "Daily";
        string target = daily ? "日常模式" : "考试模式";
        ReviewNotice.Text = "可能需要 Windows 管理员授权。";
        if (review.Capability == "classroom.restore")
        {
            ReviewScope.Text = "切换未完成";
            ReviewTitle.Text = "恢复切换前的设置";
            ReviewChanges.Text = RecoveryText.Text;
            ReviewRuntime.Text = "只恢复自启动与录课设置，当前运行的软件保持原状。";
            ConfirmModeReview.Content = "确认恢复";
        }
        else
        {
            bool retry = review.Capability == "classroom.retry";
            ReviewScope.Text = retry ? "继续上次未完成的切换" : review.Running ? "设置与运行中的软件" : "仅应用设置";
            ReviewTitle.Text = retry ? $"重试切换到{target}" : review.Running ? $"即时切换到{target}" : $"应用{target}设置";
            ReviewChanges.Text = retry ? "将先核实当前软件的运行状态，再继续上次未完成的操作。" : daily
                ? "开启 ClassIsland 管理员自启动，关闭 ExamAware2 登录自启动。自动录课恢复按原配置判断。"
                : "暂停 ClassIsland 管理员自启动，开启 ExamAware2 登录自启动。自动录课暂停，原计划保留。";
            ReviewRuntime.Text = (review.Running, daily, retry) switch
            {
                (false, _, _) => "当前软件不会自动退出。核实自启动登记时可能打开 ExamAware2。",
                (true, true, true) => "继续返回日常模式。已退出的考试看板不会重新打开。",
                (true, true, false) => "正常退出考试看板后，将通过管理员任务启动 ClassIsland。",
                (true, false, true) => "重新核实考试看板已就绪后，请求 ClassIsland 正常退出。",
                (true, false, false) => "准备好 ExamAware2 后，请求 ClassIsland 正常退出。"
            };
            if (review.Running)
                ReviewNotice.Text = (daily ? "请先保存并关闭所有考试编辑器、结束放映。确认即表示已完成这些操作。"
                    : "请先保存 ClassIsland 中的修改并处理弹窗。") + ReviewNotice.Text;
            ConfirmModeReview.Content = retry ? "确认重试" : review.Running ? "确认即时切换" : "确认应用设置";
        }

        ModeOverview.Visibility = Visibility.Collapsed;
        ModeReview.Visibility = Visibility.Visible;
        ModeScroll.ScrollToTop();
        CancelModeReview.Focus();
    }

    private void DismissReview(bool restoreFocus = false)
    {
        if (_review is not { } review) return;
        _review = null;
        ModeReview.Visibility = Visibility.Collapsed;
        ModeOverview.Visibility = Visibility.Visible;
        if (restoreFocus)
        {
            review.Source.Focus();
            review.Source.BringIntoView();
        }
    }

    private void InvalidateReview()
    {
        DismissReview();
        SetOperationFeedback("状态已变化，本次操作未提交。请核对最新结果后再选择。");
        ModeScroll.ScrollToTop();
    }

    private void CancelReviewClicked(object sender, RoutedEventArgs e) => DismissReview(restoreFocus: true);

    private async void ConfirmReviewClicked(object sender, RoutedEventArgs e)
    {
        if (_review is not { } review || !ModeReview.IsVisible) return;
        if (!ReviewCurrent(review)) { InvalidateReview(); return; }
        long visit = _workspaceVisit;
        _review = null;
        _verificationCancelled = false;
        ReviewActions.Visibility = Visibility.Collapsed;
        ReviewProgress.Text = "正在核对管理权限…";
        ReviewProgress.Visibility = Visibility.Visible;
        ModeScroll.ScrollToTop();
        try
        {
            await SendAsync(review.Capability, review.Target, review.State.Revision, review.Running);
        }
        finally
        {
            ModeReview.Visibility = ReviewProgress.Visibility = Visibility.Collapsed;
            ModeOverview.Visibility = ReviewActions.Visibility = Visibility.Visible;
            if (!_closing && visit == _workspaceVisit && WorkspacePanel.Visible(this))
            {
                ModeScroll.ScrollToTop();
                if (_verificationCancelled && review.Source.IsEnabled)
                {
                    review.Source.Focus();
                    review.Source.BringIntoView();
                }
            }
        }
    }
}
