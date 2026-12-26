using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed record SubjectSelection(Guid Profile, string Plan, DateOnly Date, LessonSlot Lesson);
    private SubjectSelection? _subjectTarget;

    private SubjectSelection? CurrentSubject()
    {
        if (ViewSource is not { } source || source.ProfileId == Guid.Empty || source.Date != _viewDate ||
            Plans.SelectedItem is not PlanRow { Lesson: { Enabled: true, Number: > 0 } lesson } row ||
            lesson.SubjectId == Guid.Empty || !row.Key.StartsWith($"{source.ProfileId:N}/", StringComparison.Ordinal) ||
            !source.Lessons.Contains(lesson)) return null;
        return new(source.ProfileId, source.Name, source.Date, lesson);
    }

    private void RefreshSubjectActions()
    {
        var target = CurrentSubject();
        if (target != _subjectTarget)
        {
            _subjectTarget = target;
            SubjectFeedback.Text = "";
            SubjectFeedback.Visibility = Visibility.Collapsed;
        }
        SubjectActions.IsEnabled = _writable && target is not null;
        ChooseSubject.Content = target is null ? "去选课程" : "换一门课";
        if (target is null)
        {
            SubjectTarget.Text = "科目录课设置";
            SubjectTarget.ToolTip = null;
            SubjectPolicy.Text = "先在「当天课程」选一节课，再设置这个科目的长期安排。";
            AllowSubject.Content = "总是允许";
            ExcludeSubject.Content = "总是排除";
            ResetSubject.IsEnabled = false;
            return;
        }

        string subject = target.Lesson.Subject;
        string plan = string.IsNullOrWhiteSpace(target.Plan) ? "当前课表" : target.Plan;
        SubjectTarget.Text = $"{subject} · {plan}";
        SubjectTarget.ToolTip = $"课表档案 {target.Profile}";
        string label = subject.Length <= 10 ? subject : "此科目";
        AllowSubject.Content = $"总是允许{label}";
        ExcludeSubject.Content = $"总是排除{label}";
        var saved = _book.Subjects.FirstOrDefault(s => s.ProfileId == target.Profile && s.SubjectId == target.Lesson.SubjectId);
        string policy = saved switch
        {
            { Explicit: true, Allow: true } => "总是允许",
            { Explicit: true } => "总是排除",
            { Allow: false } => "默认排除",
            _ when _book.ExcludedNames.Contains(CalendarRecordingPlanner.NormalizeSubject(subject)) => "默认排除",
            _ => "跟随每周规则"
        };
        SubjectPolicy.Text = $"档案 {target.Profile.ToString("N")[..8]} · {policy}。单日安排优先。";
        ResetSubject.IsEnabled = saved is { Explicit: true };
    }

    private void ChooseSubjectClicked(object sender, RoutedEventArgs e)
    {
        AutoSections.SelectedIndex = 0;
        Plans.UpdateLayout();
        Plans.BringIntoView();
        Plans.Focus();
    }

    private void SetSubject(bool? allow)
    {
        if (!_writable || _subjectTarget is not { } target || target != CurrentSubject())
        {
            RefreshSubjectActions();
            return;
        }
        var lesson = target.Lesson;
        string action = allow == true ? "允许" : "排除";
        string message = allow is null ? $"「{lesson.Subject}」已恢复默认设置。" : $"已在当前档案中{action}「{lesson.Subject}」。";
        ClearPlanFeedback();
        ChangeBook(b =>
        {
            var others = b.Subjects.Where(s => s.ProfileId != target.Profile || s.SubjectId != lesson.SubjectId);
            return b with { Subjects = allow is null ? others.ToArray() :
                others.Append(new(target.Profile, lesson.SubjectId, allow.Value)).ToArray() };
        }, message, (text, error) =>
        {
            if (_subjectTarget != target) return;
            SubjectFeedback.Text = text;
            SubjectFeedback.SetResourceReference(TextBlock.ForegroundProperty, FeedbackBrush(error));
            SubjectFeedback.Visibility = Visibility.Visible;
        });
    }

    private void AllowSubjectClicked(object sender, RoutedEventArgs e) => SetSubject(true);
    private void ExcludeSubjectClicked(object sender, RoutedEventArgs e) => SetSubject(false);
    private void ResetSubjectClicked(object sender, RoutedEventArgs e) => SetSubject(null);
}
