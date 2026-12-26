using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed record SubjectOption(Guid Id, string Name);

    // A refreshed timetable supplies choices, never the identity of a saved filter or draft.
    private sealed record RuleSubjects(Guid? Profile, Guid[] Ids, bool Reselecting = false)
    {
        public static readonly RuleSubjects Empty = new(null, []);
        public static RuleSubjects Saved(RecurringRecordingRule rule) => new(
            rule.IsFixed ? rule.DormantSubjectProfileId : rule.ProfileId, rule.Filter.SubjectIds ?? []);
    }

    private RuleSubjects _ruleSubjects = RuleSubjects.Empty;
    private const string ProfileBlocked = "未保存。原档案的录课安排未更改。";
    private const string UnknownProfileBlocked = "未保存。请先确认科目所属的课表。";
    private Guid? _listedProfile;
    private Guid? CurrentRuleProfile => ViewSource is { } source && source.Date == _viewDate &&
        source.ProfileId != Guid.Empty ? source.ProfileId : null;

    private string? SubjectReviewReason()
    {
        if (_ruleSubjects.Profile is not { } origin)
            return _ruleSubjects.Ids.Length == 0 ? null : CurrentRuleProfile.HasValue
                ? "无法确认这些科目来自哪份课表。请重新选择科目。"
                : "无法确认这些科目来自哪份课表。请加载课表后重新选择。";
        if (CurrentRuleProfile is { } current)
            return origin == current ? null : "这些科目来自另一份课表。请切回原课表，或重新选择科目。";
        // Allow edits such as renaming an existing rule while the timetable is offline.
        if (SelectedRule is { } rule && (rule.IsFixed || _ruleSubjects.Reselecting || rule.ProfileId != origin))
            return "课表暂未加载。请加载原档案，或连接后重新选择科目。";
        return null;
    }

    private void PopulateSubjects()
    {
        _listedProfile = CurrentRuleProfile;
        var options = (_listedProfile is not null ? ViewSource!.Lessons.Select(l => new SubjectOption(l.SubjectId, l.Subject)) : [])
            .Where(s => s.Id != Guid.Empty).DistinctBy(s => s.Id).ToList();
        // A subject missing on this particular day can still occur later in the week.
        var selected = _ruleSubjects.Ids.ToHashSet();
        if (SubjectReviewReason() is not null) options.Clear();
        else
            foreach (var id in selected.Where(id => options.All(s => s.Id != id)))
                options.Add(new(id, "当前课表未包含：" + id.ToString("N")[..8]));
        bool wasSetting = _setting;
        _setting = true;
        try
        {
            Subjects.UnselectAll();
            Subjects.ItemsSource = SelectedRule is null ? null : options;
            foreach (var option in options.Where(o => selected.Contains(o.Id))) Subjects.SelectedItems.Add(option);
        }
        finally { _setting = wasSetting; }
    }

    private void RuleSubjectsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_setting || !Subjects.IsEnabled || SelectedRule is not { } rule ||
            _listedProfile != CurrentRuleProfile || SubjectReviewReason() is not null) return;
        var ids = Subjects.SelectedItems.Cast<SubjectOption>().Select(s => s.Id).ToArray();
        var saved = RuleSubjects.Saved(rule);
        var origin = ids.Length == 0 && !_ruleSubjects.Reselecting
            ? saved.Profile : _ruleSubjects.Profile ?? CurrentRuleProfile;
        _ruleSubjects = origin == saved.Profile && ids.ToHashSet().SetEquals(saved.Ids)
            ? saved : new(origin, ids, _ruleSubjects.Reselecting);
        CaptureRuleDraft();
        UpdateRuleActions();
    }

    private void UpdateRuleSubjectActions(bool available, bool fixedTime)
    {
        if (_listedProfile != CurrentRuleProfile) PopulateSubjects();
        var reason = fixedTime ? null : SubjectReviewReason();
        if (SubjectReviewText.Text != (reason ?? "") && ErrorText.Text is ProfileBlocked or UnknownProfileBlocked)
            ClearPlanFeedback();
        RuleSubjectPanel.Visibility = fixedTime ? Visibility.Collapsed : Visibility.Visible;
        SubjectReview.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
        SubjectReviewText.Text = reason ?? "";
        RuleSubjectChoices.Visibility = reason is null ? Visibility.Visible : Visibility.Collapsed;
        RuleSubjectChoices.IsEnabled = reason is null;
        bool canChoose = available && !fixedTime && reason is null && CurrentRuleProfile.HasValue;
        Subjects.IsEnabled = canChoose && AllSubjects.IsChecked != true;
        SaveMargins.IsEnabled = available && !fixedTime && SelectedRule is { IsFixed: false } &&
            reason is null && !_ruleSubjects.Reselecting;
        bool canReselect = available && reason is not null && CurrentRuleProfile.HasValue;
        ReselectSubjects.Visibility = canReselect ? Visibility.Visible : Visibility.Collapsed;
        ReselectSubjects.SetTarget(canReselect ? (SelectedRule!.Id, CurrentRuleProfile) : null);
        RuleSubjectHint.Text = CurrentRuleProfile is null ? "课表暂未加载，已选科目会保留。" :
            !_ruleSubjects.Reselecting ? "关闭“全部科目”后，可逐项点击选择。科目来自当前课表。" :
            AllSubjects.IsChecked == true ? "已选全部科目，保存每周安排后生效。" :
            _ruleSubjects.Ids.Length == 0 ? "请选择要录制的科目，或勾选“全部科目”。" :
            $"已选 {_ruleSubjects.Ids.Length} 门科目，保存每周安排后生效。";
    }

    private void ReselectSubjectsClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || RuleKind.SelectedIndex != 0 || SelectedRule is not { } rule ||
            CurrentRuleProfile is not { } current || SubjectReviewReason() is null ||
            !Equals(ReselectSubjects.Target, (rule.Id, (Guid?)current))) return;
        _ruleSubjects = new(current, [], Reselecting: true);
        _setting = true;
        try
        {
            AllSubjects.IsChecked = false;
            PopulateSubjects();
        }
        finally { _setting = false; }
        CaptureRuleDraft();
        UpdateRuleActions();
        AllSubjects.Focus();
        RuleSubjectPanel.BringIntoView();
    }

    private bool CheckRuleSubjects()
    {
        if (SubjectReviewReason() is not null)
            SetPlanFeedback(_ruleSubjects.Profile.HasValue ? ProfileBlocked : UnknownProfileBlocked);
        else if (RuleEnabled.IsChecked == true && AllSubjects.IsChecked != true && _ruleSubjects.Ids.Length == 0)
            return RuleFieldError(AllSubjects, RuleSubjectsError, CurrentRuleProfile.HasValue
                ? "请选择科目，或勾选“全部科目”。" : "请加载课表后选择科目，或勾选“全部科目”。");
        else if (AllSubjects.IsChecked != true && _ruleSubjects.Ids.Length > 64)
            return RuleFieldError(AllSubjects, RuleSubjectsError, "最多选择 64 门科目。");
        else return true;
        if (ReselectSubjects.IsVisible) ReselectSubjects.Focus();
        else SubjectReview.Focus();
        RuleSubjectPanel.BringIntoView();
        return false;
    }
}
