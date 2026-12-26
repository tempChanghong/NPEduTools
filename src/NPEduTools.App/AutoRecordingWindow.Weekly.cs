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
        string Numbers, bool All, RuleSubjects Subjects,
        string? RejectedFrom = null, string? RejectedUntil = null)
    {
        public static RuleDraft FromRule(RecurringRecordingRule rule) => new(rule.Name, rule.Enabled, rule.IsFixed,
            rule.From?.ToDateTime(TimeOnly.MinValue), rule.Until?.ToDateTime(TimeOnly.MinValue),
            rule.FixedStart?.ToString("HH:mm") ?? "10:00", rule.FixedEnd?.ToString("HH:mm") ?? "10:40",
            rule.UseDefaultExclusions, rule.Filter.BeforeMinutes, rule.Filter.AfterMinutes, rule.Filter.Weekdays,
            string.Join(",", rule.Filter.LessonNumbers ?? []), rule.Filter.AllSubjects, RuleSubjects.Saved(rule));

        public bool Matches(RuleDraft saved) =>
            this with { Subjects = saved.Subjects } == saved && Subjects.Profile == saved.Subjects.Profile &&
            Subjects.Ids.ToHashSet().SetEquals(saved.Subjects.Ids);
    }

    private sealed class RuleChoice(RecurringRecordingRule rule, int position) : INotifyPropertyChanged
    {
        public RecurringRecordingRule Rule => rule;
        public string Name { get; private set; } = "";
        public string Detail { get; private set; } = "";
        public string Label => $"{Name} · {Detail}";
        public bool Ambiguous { get; private set; }
        public string SavedTarget => Ambiguous ? $"第 {position} 条规则「{rule.Name.Trim()}」" : $"规则「{rule.Name.Trim()}」";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update(string name, bool dirty, bool duplicate)
        {
            string status = dirty ? "未保存" :
                $"{(rule.IsFixed ? "固定时段" : "跟随课表")} · {(rule.Enabled ? "已启用" : "已停用")}";
            string detail = duplicate ? $"第 {position} 条 · {status}" : status;
            if (Name == name && Detail == detail) return;
            Ambiguous = duplicate;
            Name = name;
            Detail = detail;
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    private readonly Dictionary<Guid, RuleDraft> _ruleDrafts = [];
    private RecurringRecordingRule? SelectedRule => (RuleList.SelectedItem as RuleChoice)?.Rule;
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
        Subjects.SelectionChanged += RuleSubjectsChanged;
    }

    private void RuleEdited(object? sender, RoutedEventArgs e) => CaptureRuleDraft();

    private void CaptureRuleDraft()
    {
        if (_setting || RuleList.SelectedItem is not RuleChoice choice) return;
        ClearRuleFieldError();
        CancelRuleDeletion();
        ClearPlanFeedback();
        var draft = new RuleDraft(RuleName.Text, RuleEnabled.IsChecked == true, RuleKind.SelectedIndex == 1,
            RuleFrom.SelectedDate, RuleUntil.SelectedDate, RuleStart.Text, RuleEnd.Text, UseExclusions.IsChecked == true,
            LeadMinutes.SelectedItem as int?, TailMinutes.SelectedItem as int?, SelectedWeekdays, Numbers.Text,
            AllSubjects.IsChecked == true, _ruleSubjects,
            _fromInput.Rejected, _untilInput.Rejected);
        bool dirty = !draft.Matches(RuleDraft.FromRule(choice.Rule));
        if (dirty) _ruleDrafts[choice.Rule.Id] = draft;
        else _ruleDrafts.Remove(choice.Rule.Id);
        UpdateRuleLabels();
        RestoreRule.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private string RuleDisplayName(RecurringRecordingRule rule)
    {
        string name = (_ruleDrafts.GetValueOrDefault(rule.Id)?.Name ?? rule.Name).Trim();
        return name.Length == 0 ? "未命名规则" : name;
    }

    private string NextRuleName()
    {
        var used = _book.Recurring.Select(r => r.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        used.UnionWith(_book.Recurring.Select(RuleDisplayName));
        for (int number = 1; ; number++)
        {
            string name = $"新规则 {number}";
            if (!used.Contains(name)) return name;
        }
    }

    private void UpdateRuleLabels()
    {
        // A rename can resolve a collision on another row. Keep the item instances
        // and selection intact while the teacher is typing in the editor.
        if (RuleList.ItemsSource is not RuleChoice[] choices) return;
        // Both the displayed draft and the saved name in a deletion prompt identify this row.
        var owners = new Dictionary<string, RuleChoice>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<RuleChoice>();
        void Register(RuleChoice choice, string name)
        {
            if (owners.TryAdd(name, choice) || owners[name] == choice) return;
            ambiguous.Add(owners[name]);
            ambiguous.Add(choice);
        }
        foreach (var choice in choices)
        {
            Register(choice, choice.Rule.Name.Trim());
            Register(choice, RuleDisplayName(choice.Rule));
        }
        foreach (var choice in choices)
            choice.Update(RuleDisplayName(choice.Rule), _ruleDrafts.ContainsKey(choice.Rule.Id), ambiguous.Contains(choice));
    }

    private void RefreshRuleList(Guid? selected = null)
    {
        _setting = true;
        try
        {
            var choices = _book.Recurring.Select((rule, index) => new RuleChoice(rule, index + 1)).ToArray();
            RuleList.ItemsSource = choices;
            UpdateRuleLabels();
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
        ClearRuleFieldError();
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
            _ruleSubjects = fields?.Subjects ?? RuleSubjects.Empty;
            PopulateSubjects();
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
        DeleteRule.SetTarget(available ? SelectedRule!.Id : null);
        if (!available && ConfirmRuleDelete.Target is not null) CancelRuleDeletion();
        NewRule.IsEnabled = _writable;
        RuleEditor.IsEnabled = RuleActions.IsEnabled = available;
        FixedRuleFields.Visibility = fixedTime ? Visibility.Visible : Visibility.Collapsed;
        LeadMinutes.IsEnabled = TailMinutes.IsEnabled = AllSubjects.IsEnabled = Numbers.IsEnabled =
            UseExclusions.IsEnabled = available && !fixedTime;
        UpdateRuleSubjectActions(available, fixedTime);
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
        ConfirmRuleDelete.SetTarget(null);
        RuleDeletePanel.Visibility = Visibility.Collapsed;
    }

    private void CancelRuleDeleteClicked(object sender, RoutedEventArgs e)
    {
        CancelRuleDeletion();
        DeleteRule.Focus();
    }

    private void DeleteRuleClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || RuleList.SelectedItem is not RuleChoice choice || !Equals(DeleteRule.Target, choice.Rule.Id)) return;
        var rule = choice.Rule;
        var draft = _ruleDrafts.GetValueOrDefault(rule.Id);
        if (!rule.Enabled && draft is null && !choice.Ambiguous) { DeleteWeeklyRule(choice); return; }
        ClearPlanFeedback();
        ConfirmRuleDelete.SetTarget(rule.Id);
        bool renamed = draft is not null && draft.Name.Trim() != rule.Name.Trim();
        RuleDeleteTitle.Text = renamed ? $"删除已保存的{choice.SavedTarget}？" : $"删除{choice.SavedTarget}？";
        string effect = rule.Enabled ? "此规则将不再安排录课。单日安排不变。" : "这条规则已停用。";
        string loss = draft is null ? "" : renamed
            ? $"未保存的草稿「{choice.Name}」也会丢失。" : "未保存的修改也会丢失。";
        RuleDeleteDetail.Text = effect + loss;
        RuleDeletePanel.Visibility = Visibility.Visible;
        RuleScroll.ScrollToTop();
        CancelRuleDelete.Focus();
        RuleDeletePanel.BringIntoView();
    }

    private void ConfirmRuleDeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_writable && ConfirmRuleDelete.Target is Guid id && RuleList.SelectedItem is RuleChoice choice && id == choice.Rule.Id)
            DeleteWeeklyRule(choice);
    }

    private void DeleteWeeklyRule(RuleChoice choice)
    {
        if (!ChangeBook(b => b with { Recurring = b.Recurring.Where(r => r.Id != choice.Rule.Id).ToArray() },
            $"已删除{choice.SavedTarget}。")) return;
        _ruleDrafts.Remove(choice.Rule.Id);
        RefreshRuleList();
        if (SelectedRule is null) NewRule.Focus();
        else RuleList.Focus();
    }
}
