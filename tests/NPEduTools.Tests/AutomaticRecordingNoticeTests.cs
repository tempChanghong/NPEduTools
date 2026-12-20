using NPEduTools.App;
using NPEduTools.Contracts;

namespace NPEduTools.Tests;

public sealed class AutomaticRecordingNoticeTests
{
    private static AutomaticRecordingState Recovering { get; } =
        new(true, Guid.NewGuid(), "正在重新核对学校时间。", null, [], NextState: "Recovering");

    [Fact]
    public void UnconfirmedStatusDoesNotPresentStaleReviewOrRestart()
    {
        var review = Recovering with { Enabled = false, NextState = "ReviewRequired", Message = "学校日期发生跳变。" };

        var notice = HomeRecordingPresentation.AutomaticNotice(review, confirmed: false, restartNeedsEnable: true);

        if (notice is not null)
        {
            Assert.False(notice.NeedsAction);
            Assert.DoesNotContain(review.Message, notice.Detail);
            Assert.DoesNotContain("重启", notice.Title + notice.Detail);
            Assert.NotEqual("TeacherErrorBrush", notice.Brush);
        }
    }

    [Fact]
    public void RecoveringShowsAnAmberNoticeWithoutRequiringAction()
    {
        var notice = HomeRecordingPresentation.AutomaticNotice(Recovering, confirmed: true, restartNeedsEnable: false);

        Assert.NotNull(notice);
        Assert.Contains("恢复", notice.Title);
        Assert.Contains(Recovering.Message, notice.Detail);
        Assert.Equal("TeacherWarningBrush", notice.Brush);
        Assert.False(notice.NeedsAction);
    }

    [Theory]
    [InlineData("学校日期发生跳变，请核对课表后重新开启自动录课。")]
    [InlineData("自动恢复超时，请核对学校时间后重新开启自动录课。")]
    public void ReviewShowsTheActualReasonAndRequiresAction(string reason)
    {
        var review = Recovering with { Enabled = false, NextState = "ReviewRequired", Message = reason };

        var notice = HomeRecordingPresentation.AutomaticNotice(review, confirmed: true, restartNeedsEnable: false);

        Assert.NotNull(notice);
        Assert.Contains("核对", notice.Title);
        Assert.Contains(reason, notice.Detail);
        Assert.Equal("TeacherErrorBrush", notice.Brush);
        Assert.True(notice.NeedsAction);
    }

    [Fact]
    public void RestartRequiresManualEnable()
    {
        var freshHost = new AutomaticRecordingState(false, Guid.Empty, "自动录制未启用", null, [], NextState: "Disabled");

        var notice = HomeRecordingPresentation.AutomaticNotice(freshHost, confirmed: true, restartNeedsEnable: true);

        Assert.NotNull(notice);
        Assert.Contains("重启", notice.Title + notice.Detail);
        Assert.Contains("开启", notice.Title + notice.Detail);
        Assert.Equal("TeacherWarningBrush", notice.Brush);
        Assert.True(notice.NeedsAction);
    }

    [Fact]
    public void ConfirmedDisableWithAnOwnerIsNotAnActionableWarning()
    {
        var disabled = Recovering with { Enabled = false, NextState = "Disabled", Message = "自动录课已停用。" };

        var notice = HomeRecordingPresentation.AutomaticNotice(disabled, confirmed: true, restartNeedsEnable: false);

        Assert.NotNull(notice);
        Assert.Equal("TeacherMutedBrush", notice.Brush);
        Assert.False(notice.NeedsAction);
    }

    [Theory]
    [InlineData("Recovering", true, "模式")]
    [InlineData("Suspended", false, "模式")]
    [InlineData("SkippedToday", false, "今天")]
    public void PauseTakesPriorityOverRecovery(string nextState, bool suspendedByMode, string pauseSource)
    {
        var paused = Recovering with { NextState = nextState, SuspendedByMode = suspendedByMode };

        var notice = HomeRecordingPresentation.AutomaticNotice(paused, confirmed: true, restartNeedsEnable: false);

        Assert.NotNull(notice);
        Assert.Contains(nextState == "SkippedToday" ? "已跳过" : "暂停", notice.Title);
        Assert.Contains(pauseSource, notice.Title + notice.Detail);
        Assert.DoesNotContain(Recovering.Message, notice.Detail);
        Assert.Equal("TeacherMutedBrush", notice.Brush);
        Assert.False(notice.NeedsAction);
    }

    [Fact]
    public void ModePauseKeepsTheReasonAnOperatorMustReview()
    {
        const string reason = "学校日期发生跳变，请核对课表。";
        var paused = Recovering with { Enabled = false, SuspendedByMode = true, NextState = "ReviewRequired", Message = reason };

        var notice = HomeRecordingPresentation.AutomaticNotice(paused, confirmed: true, restartNeedsEnable: false);

        Assert.NotNull(notice);
        Assert.Contains("暂停", notice.Title);
        Assert.Contains(reason, notice.Detail);
        Assert.Equal("TeacherMutedBrush", notice.Brush);
        Assert.True(notice.NeedsAction);
    }

    [Fact]
    public void ModePauseKeepsTheNeedToReenableAfterRestart()
    {
        var paused = new AutomaticRecordingState(false, Guid.Empty, "当前模式已暂停自动录课计划。", null, [],
            SuspendedByMode: true, NextState: "Disabled");

        var notice = HomeRecordingPresentation.AutomaticNotice(paused, confirmed: true, restartNeedsEnable: true);

        Assert.NotNull(notice);
        Assert.Contains("暂停", notice.Title);
        Assert.Contains("重启", notice.Detail);
        Assert.Equal("TeacherMutedBrush", notice.Brush);
        Assert.True(notice.NeedsAction);
    }

    [Fact]
    public void ReadyScheduleDoesNotShowAnExtraNotice()
    {
        var start = new DateTimeOffset(2031, 4, 7, 19, 15, 0, TimeSpan.Zero);
        var ready = Recovering with { NextState = "Ready", Next = new("数学", start, start.AddMinutes(45)) };

        Assert.Null(HomeRecordingPresentation.AutomaticNotice(ready, confirmed: true, restartNeedsEnable: false));
    }
}
