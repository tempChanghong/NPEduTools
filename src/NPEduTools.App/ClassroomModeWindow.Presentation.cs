using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class ClassroomModeWindow
{
    private void ModeSizeChanged(object sender, SizeChangedEventArgs e) => UpdateModeLayout();

    private void UpdateModeLayout()
    {
        if (ModeChoices is null || ExamButton is null) return;
        bool embedded = WorkspacePanel.Embedded(this);
        bool compact = ModeScroll.ActualWidth < 650;
        bool examFirst = compact && embedded && _state?.Mode == "Daily";
        ModePage.Margin = embedded ? new(4, 0, 4, 12) : new(18, 12, 18, 18);
        ModeLabels.Visibility = ModeDivider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ModeChoices.ColumnDefinitions[2].Width = compact ? new(0) : new(1, GridUnitType.Star);
        Grid.SetColumn(ExamCard, compact ? 1 : 2);
        Grid.SetRow(DailyCard, examFirst ? 1 : 0);
        Grid.SetRow(ExamCard, compact && !examFirst ? 1 : 0);
        DailyCard.Margin = new(0, 0, 0, compact && !examFirst ? 18 : 0);
        ExamCard.Margin = new(0, 0, 0, examFirst ? 18 : 0);
        DailyButton.TabIndex = examFirst ? 1 : 0;
        ExamButton.TabIndex = examFirst ? 0 : 1;
    }

    private void UpdatePrimaryAction(ClassroomModeState? state)
    {
        Button? primary = null;
        if (RefreshButton.IsEnabled && _awaitingVerification) primary = RefreshButton;
        else if (RetryButton.IsEnabled) primary = RetryButton;
        else if (RestoreButton.IsEnabled) primary = RestoreButton;
        else if (DailyButton.IsEnabled) primary = state?.Mode == "Daily" ? ExamButton : DailyButton;

        ApplyActionStyle(DailyButton);
        ApplyActionStyle(ExamButton);
        ApplyActionStyle(RefreshButton, "TeacherQuiet");
        ApplyActionStyle(RetryButton);
        ApplyActionStyle(RestoreButton);
        UpdateSwitchActionLabels();
        // A pending rollback blocks new mode changes. Keep the recovery commands and configuration checks together.
        ModeComparison.Visibility = SwitchRunning.Visibility = state?.Recovery is null ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Visibility = state?.Recovery is null ? Visibility.Collapsed : Visibility.Visible;
        string badge = state is null || state.Busy || ClassroomModePresentation.From(state).Attention
            ? "TeacherWarningBrush" : state.MatchesMode == true ? "TeacherSuccessBrush" : "TeacherMutedBrush";
        ModeTitle.SetResourceReference(ForegroundProperty, badge);
        PauseText.SetResourceReference(ForegroundProperty, state?.AutomaticPaused == true ? "TeacherWarningBrush" : "TeacherMutedBrush");

        void ApplyActionStyle(Button button, string secondary = "TeacherButton") =>
            button.SetResourceReference(StyleProperty, button == primary ? "TeacherPrimary" : secondary);
    }
    private void SwitchOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_review?.Capability == "classroom.set") DismissReview();
        UpdateSwitchActionLabels();
        RenderSwitchPreview();
    }

    private void UpdateSwitchActionLabels()
    {
        if (DailyButton is null || ExamButton is null) return;
        bool running = SwitchRunning.IsChecked == true;
        DailyButton.Content = _automaticSession.HasValue && DailyAlreadyMatches(_state, "Daily", running)
            ? "核对日常设置" : SwitchActionName("Daily", running);
        ExamButton.Content = SwitchActionName("Exam", running);
    }

    private static string SwitchActionName(string target, bool running)
    {
        string name = target == "Daily" ? "日常" : "考试";
        return running ? $"即时切换到{name}模式" : $"应用{name}设置";
    }

    private void RenderSwitchPreview()
    {
        if (DailyRuntimePreview is null || ExamRuntimePreview is null) return;
        bool running = SwitchRunning.IsChecked == true;
        SwitchHint.Text = running ? "会启动和退出软件，请先保存工作。" :
            "当前软件不会自动退出，核实自启动时可能打开考试看板。";
        DailyRuntimePreview.Visibility = ExamRuntimePreview.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        DailyRuntimePreview.Text = running ? "正常退出考试看板，再启动 ClassIsland。" : "";
        ExamRuntimePreview.Text = running ? "准备好考试看板，再退出 ClassIsland。" : "";
    }
    private void RenderActualResults(ClassroomModeState? state)
    {
        ActualCheckedAtText.Text = state?.Actual is not null && state.CheckedAt is { } at
            ? $"核实于 {at.ToLocalTime():MM-dd HH:mm:ss}" : "尚未核实实际设置";
        ActualClassIslandText.Text = state?.Actual is { } actual ? "ClassIsland 自启动：" + Enabled(actual.ClassIslandEnabled) : "ClassIsland 自启动：尚未核实";
        ActualExamAwareText.Text = state?.Actual is { } exam ? "ExamAware2 自启动：" + Enabled(exam.ExamAwareEnabled) : "ExamAware2 自启动：尚未核实";
        bool needsAttention = state is null or { Busy: true } or { Runtime: not null, Recovery: null };
        RuntimeProgressText.Visibility = needsAttention || _sending ? Visibility.Visible : Visibility.Collapsed;
        RecoveryText.Visibility = state?.Recovery is not null ? Visibility.Visible : Visibility.Collapsed;
        RuntimeProgressText.Text = state is null ? "软件切换与恢复状态未知。" :
            _sending ? "正在等待管理验证或后台回执；本次执行结果尚未确认。" :
            state.Busy ? "正在切换或核实设置…" :
            state.Runtime is { } runtime ? $"切换到{ModeName(runtime.Target)}尚未完成。处理后可重试。" : "";
        RenderSwitchPreview();
    }
}
