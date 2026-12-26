using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    // Keep incomplete text (including invalid times and lesson numbers) out of the executable plan.
    private sealed record RuleDraft(string Name, bool Enabled, bool Fixed, DateTime? From, DateTime? Until,
        string Start, string End, bool UseExclusions, int? Before, int? After, int Weekdays,
        string Numbers, bool All, Guid[] Subjects, Guid? SubjectProfile = null,
        string? RejectedFrom = null, string? RejectedUntil = null)
    {
        public static RuleDraft FromRule(RecurringRecordingRule rule) => new(rule.Name, rule.Enabled, rule.IsFixed,
            rule.From?.ToDateTime(TimeOnly.MinValue), rule.Until?.ToDateTime(TimeOnly.MinValue),
            rule.FixedStart?.ToString("HH:mm") ?? "10:00", rule.FixedEnd?.ToString("HH:mm") ?? "10:40",
            rule.UseDefaultExclusions, rule.Filter.BeforeMinutes, rule.Filter.AfterMinutes, rule.Filter.Weekdays,
            string.Join(",", rule.Filter.LessonNumbers ?? []), rule.Filter.AllSubjects, rule.Filter.SubjectIds ?? []);

        public bool Matches(RuleDraft saved) =>
            this with { Subjects = saved.Subjects, SubjectProfile = saved.SubjectProfile } == saved &&
            Subjects.ToHashSet().SetEquals(saved.Subjects);
    }

    private sealed class RuleChoice(RecurringRecordingRule rule, bool dirty) : INotifyPropertyChanged
    {
        public RecurringRecordingRule Rule => rule;
        public string Label => dirty ? $"未保存 · {rule.Name}" :
            $"{rule.Name} · {(rule.IsFixed ? "固定时段" : "跟随课表")} · {(rule.Enabled ? "已启用" : "已停用")}";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void MarkDraft(bool value)
        {
            if (dirty == value) return;
            dirty = value;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
    }

    private readonly Dictionary<Guid, RuleDraft> _ruleDrafts = [];
    private RecurringRecordingRule? SelectedRule => (RuleList.SelectedItem as RuleChoice)?.Rule;
    private Guid? _deleteRuleId;
    private int SelectedWeekdays => Weekdays.Children.Cast<CheckBox>().Where(c => c.IsChecked == true)
        .Sum(c => 1 << int.Parse((string)c.Tag));

    private void TrackRuleEdits()
    {
        foreach (var text in new[] { RuleName, RuleStart, RuleEnd, Numbers }) text.TextChanged += RuleEdited;
        foreach (var choice in new[] { LeadMinutes, TailMinutes, RuleKind }) choice.SelectionChanged += RuleEdited;
        foreach (var box in Weekdays.Children.Cast<CheckBox>().Concat([RuleEnabled, UseExclusions, AllSubjects]))
        {
            box.Checked += RuleEdited;
            box.Unchecked += RuleEdited;
        }
        Subjects.SelectionChanged += RuleEdited;
    }

    private void RuleEdited(object? sender, RoutedEventArgs e) => CaptureRuleDraft();

    private void CaptureRuleDraft()
    {
        if (_setting || RuleList.SelectedItem is not RuleChoice choice) return;
        CancelRuleDeletion();
        ClearPlanFeedback();
        var selected = Subjects.SelectedItems.Cast<SubjectOption>().Select(s => s.Id).ToArray();
        var subjectProfile = _ruleDrafts.GetValueOrDefault(choice.Rule.Id)?.SubjectProfile ?? ViewSource?.ProfileId;
        var draft = new RuleDraft(RuleName.Text, RuleEnabled.IsChecked == true, RuleKind.SelectedIndex == 1,
            RuleFrom.SelectedDate, RuleUntil.SelectedDate, RuleStart.Text, RuleEnd.Text, UseExclusions.IsChecked == true,
            LeadMinutes.SelectedItem as int?, TailMinutes.SelectedItem as int?, SelectedWeekdays, Numbers.Text,
            AllSubjects.IsChecked == true, selected, selected.Length == 0 ? null : subjectProfile,
            _fromInput.Rejected, _untilInput.Rejected);
        bool dirty = !draft.Matches(RuleDraft.FromRule(choice.Rule));
        if (dirty) _ruleDrafts[choice.Rule.Id] = draft;
        else _ruleDrafts.Remove(choice.Rule.Id);
        choice.MarkDraft(dirty);
        RestoreRule.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRuleList(Guid? selected = null)
    {
        _setting = true;
        try
        {
            var choices = _book.Recurring.Select(r => new RuleChoice(r, _ruleDrafts.ContainsKey(r.Id))).ToArray();
            RuleList.ItemsSource = choices;
            RuleList.SelectedItem = choices.FirstOrDefault(c => c.Rule.Id == selected) ?? choices.FirstOrDefault();
        }
        finally { _setting = false; }
        LoadRuleEditor();
    }

    private void RuleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _setting) return;
        ClearPlanFeedback();
        LoadRuleEditor();
        RuleScroll.ScrollToTop();
    }

    private void LoadRuleEditor()
    {
        CancelRuleDeletion();
        var rule = SelectedRule;
        var draft = rule is null ? null : _ruleDrafts.GetValueOrDefault(rule.Id);
        RestoreRule.Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible;
        var fields = draft ?? (rule is null ? null : RuleDraft.FromRule(rule));
        _setting = true;
        try
        {
            RuleName.Text = fields?.Name ?? "";
            RuleEnabled.IsChecked = fields?.Enabled == true;
            RuleKind.SelectedIndex = fields is null ? -1 : fields.Fixed ? 1 : 0;
            _fromInput.Load(fields?.From, fields?.RejectedFrom);
            _untilInput.Load(fields?.Until, fields?.RejectedUntil);
            ShowRuleDateErrors();
            RuleStart.Text = fields?.Start ?? "";
            RuleEnd.Text = fields?.End ?? "";
            UseExclusions.IsChecked = fields?.UseExclusions == true;
            LeadMinutes.SelectedItem = fields?.Before;
            TailMinutes.SelectedItem = fields?.After;
            foreach (CheckBox box in Weekdays.Children)
                box.IsChecked = ((fields?.Weekdays ?? 0) & (1 << int.Parse((string)box.Tag))) != 0;
            Numbers.Text = fields?.Numbers ?? "";
            AllSubjects.IsChecked = fields?.All == true;
            PopulateSubjects(fields?.Subjects ?? []);
        }
        finally { _setting = false; }
        RuleEmpty.Visibility = RuleList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleList.Visibility = RuleList.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RuleActions.Visibility = RuleEditor.Visibility = rule is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateRuleActions();
    }

    private void UpdateRuleActions()
    {
        bool available = _writable && SelectedRule is not null;
        bool fixedTime = RuleKind.SelectedIndex == 1;
        if (!_writable && _deleteRuleId is not null) CancelRuleDeletion();
        NewRule.IsEnabled = _writable;
        RuleEditor.IsEnabled = RuleActions.IsEnabled = available;
        FixedRuleFields.Visibility = fixedTime ? Visibility.Visible : Visibility.Collapsed;
        LeadMinutes.IsEnabled = TailMinutes.IsEnabled = AllSubjects.IsEnabled = Numbers.IsEnabled =
            UseExclusions.IsEnabled = available && !fixedTime;
        SaveMargins.IsEnabled = available && !fixedTime && SelectedRule is { IsFixed: false };
        Subjects.IsEnabled = available && !fixedTime && AllSubjects.IsChecked != true;
    }

    private void RuleKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !_setting) UpdateRuleActions();
    }

    private void RestoreRuleClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is not { } rule || !_ruleDrafts.Remove(rule.Id)) return;
        ClearPlanFeedback();
        RefreshRuleList(rule.Id);
        RuleList.Focus();
    }

    private void CancelRuleDeletion()
    {
        _deleteRuleId = null;
        RuleDeletePanel.Visibility = Visibility.Collapsed;
    }

    private void CancelRuleDeleteClicked(object sender, RoutedEventArgs e)
    {
        CancelRuleDeletion();
        DeleteRule.Focus();
    }

    private void DeleteRuleClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || SelectedRule is not { } rule) return;
        bool dirty = _ruleDrafts.ContainsKey(rule.Id);
        if (!rule.Enabled && !dirty) { DeleteWeeklyRule(rule); return; }
        ClearPlanFeedback();
        _deleteRuleId = rule.Id;
        RuleDeleteTitle.Text = $"删除「{rule.Name}」？";
        RuleDeleteDetail.Text = (rule.Enabled ? "此规则将不再安排录课。单日安排不变。" : "这条规则已停用。") +
            (dirty ? "未保存的修改也会丢失。" : "");
        RuleDeletePanel.Visibility = Visibility.Visible;
        RuleScroll.ScrollToTop();
        CancelRuleDelete.Focus();
        RuleDeletePanel.BringIntoView();
    }

    private void ConfirmRuleDeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_writable && _deleteRuleId is { } id && SelectedRule is { } rule && id == rule.Id) DeleteWeeklyRule(rule);
    }

    private void DeleteWeeklyRule(RecurringRecordingRule rule)
    {
        if (!ChangeBook(b => b with { Recurring = b.Recurring.Where(r => r.Id != rule.Id).ToArray() },
            $"已删除「{rule.Name}」。")) return;
        _ruleDrafts.Remove(rule.Id);
        RefreshRuleList();
        if (SelectedRule is null) NewRule.Focus();
        else RuleList.Focus();
    }
}
