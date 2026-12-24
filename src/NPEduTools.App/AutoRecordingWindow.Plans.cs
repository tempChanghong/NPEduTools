using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private RecordingPlanBook _book = RecordingPlanBook.Create();
    private RecordingPlanBookStore _bookStore = null!;
    private RecordingPlanBook? _savedBook;
    private DateOnly? _today, _viewDate;
    private DayForecast? _forecast;
    private Guid _bridgeInstance;
    private Guid? _editingDated;
    private sealed record DatedDraft(string Name, string Start, string End);
    private readonly Dictionary<(DateOnly Date, Guid? Id), DatedDraft> _datedDrafts = [];
    private readonly Dictionary<DateOnly, (Guid? Id, bool Expanded)> _datedViews = [];
    private bool _refreshingPlans, _datedDeleted;
    private bool _ready, _setting, _followToday = true, _calendarReading;
    private int _calendarGeneration;
    private DaySchedule? ViewSource => _viewDate == _today ? _source : _forecast?.Schedule;
    private PlannedRecording[] ViewPlans => _viewDate is { } date ? CalendarRecordingPlanner.Build(_book, date, ViewSource) : [];

    private void InitializePlanBook(bool hadLegacy)
    {
        _bookStore = new(StartupPreferencesStore.PathFor(_pipe).Replace(".startup.json", ".recording-plans.json", StringComparison.Ordinal));
        try
        {
            _book = _bookStore.Read(hadLegacy && _writable ? _preview.State : null);
            if (_bookStore.Migrated)
            {
                string legacy = StartupPreferencesStore.PathFor(_pipe).Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal);
                if (!File.Exists(legacy + ".pre-plan-book.bak")) File.Copy(legacy, legacy + ".pre-plan-book.bak", false);
                else if (new FileInfo(legacy + ".pre-plan-book.bak").Length > 512 * 1024 || File.ReadAllText(legacy + ".pre-plan-book.bak") != File.ReadAllText(legacy))
                    throw new InvalidDataException("已有不同的旧规则备份，请先核对。");
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { _writable = false; SetPlanFeedback("录课计划无法读取，原文件已保留；修改及试运行已停用。"); }
        if (_writable && _bookStore.Migrated) ShowPlanNotice($"旧规则已备份并导入，暂未启用。新规则默认排除 {RecordingPlanBook.DefaultExcluded.Length} 项科目，请核对原筛选后再启用。");
        else if (_writable && _bookStore.DefaultExclusionsUpdated) ShowPlanNotice("原默认排除科目已补充周测；明确指定录制的科目和单日安排继续有效。请保存设置。");
        ExcludedNames.Text = string.Join(Environment.NewLine, _book.ExcludedNames);
        PauseThrough.SelectedDate = _book.PauseThrough?.ToDateTime(TimeOnly.MinValue);
        TrackRuleEdits();
        _ready = true;
        RefreshRuleList();
    }

    private bool _temporaryFeedback;
    private string FeedbackBrush(bool error) => !error ? "TeacherAccentBrush" :
        _writable ? "TeacherErrorBrush" : "TeacherWarningBrush";

    private void SetPlanFeedback(string text, bool error = true)
    {
        _temporaryFeedback = _writable;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, FeedbackBrush(error));
        ErrorText.Text = text;
    }

    private void ShowPlanNotice(string text)
    {
        _temporaryFeedback = false;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "TeacherWarningBrush");
        ErrorText.Text = text;
    }

    private void ClearPlanFeedback()
    {
        if (_temporaryFeedback) ErrorText.Text = "";
    }

    private void RecordingMarginsClicked(object sender, RoutedEventArgs e)
    {
        AutoSections.SelectedIndex = 1;
        if (SelectedRule is null) { NewRule.Focus(); return; }
        RecordingMarginsDetails.IsExpanded = true;
        RecordingMargins.UpdateLayout();
        RecordingMargins.BringIntoView();
        if (LeadMinutes.IsEnabled) LeadMinutes.Focus();
        else RuleList.Focus();
    }
    private void SaveMarginsClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable) return;
        if (SelectedRule is not { IsFixed: false } selected || RuleKind.SelectedIndex != 0)
        { SetPlanFeedback("请选择跟随课表的每周安排；固定时段按填写的起止时间录制。"); return; }
        if (LeadMinutes.SelectedItem is not int before || TailMinutes.SelectedItem is not int after)
        { SetPlanFeedback("请选择课前和课后分钟数。"); return; }
        bool saved = ChangeBook(b => b with { Recurring = b.Recurring.Select(r => r.Id == selected.Id
            ? r with { Filter = r.Filter with { BeforeMinutes = before, AfterMinutes = after } } : r).ToArray() },
            $"已保存「{selected.Name}」的时长。课前 {before} 分钟，课后最多 {after} 分钟。");
        if (!saved) return;
        var updated = _book.Recurring.Single(r => r.Id == selected.Id);
        if (_ruleDrafts.TryGetValue(selected.Id, out var draft) && draft.Matches(RuleDraft.FromRule(updated)))
            _ruleDrafts.Remove(selected.Id);
        RefreshRuleList(selected.Id);
    }
    private static TimeOnly ParseTime(string text) => TimeOnly.TryParseExact(text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
        ? time : throw new InvalidDataException("时间请填写 HH:mm，例如 09:58。");
    private bool ChangeBook(Func<RecordingPlanBook, RecordingPlanBook> change, string message, Action<string, bool>? feedback = null)
    {
        if (!_writable) return false;
        void Report(string text, bool error)
        {
            if (feedback is null) SetPlanFeedback(text, error);
            else feedback(text, error);
        }
        try
        {
            var next = change(_book);
            if (CalendarRecordingPlanner.Validate(next) is { } error) throw new InvalidDataException(error);
            // Commit configuration before exposing it to the rehearsal engine.
            _bookStore.Save(next); _book = next; _savedBook = next;
            RebuildPlans(); _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed); Save(); Render();
            // The plan has committed even if saving the resulting trial history fails.
            Report(_writable ? message : "录课计划已保存，但试运行记录无法保存，试运行已停止。请检查文件夹权限及剩余空间。", !_writable);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException)
        {
            var reason = error switch
            {
                UnauthorizedAccessException => "没有写入录课计划的权限，请检查文件夹权限。",
                IOException => "无法保存录课计划。请检查文件是否被占用、磁盘空间是否充足，再重试。",
                _ => error.Message
            };
            Report("未应用修改：" + reason, true);
            return false;
        }
    }
    private void NewRuleClicked(object sender, RoutedEventArgs e)
    {
        var rule = new RecurringRecordingRule(Guid.NewGuid(), "新规则", false, new(), ViewSource?.ProfileId);
        CancelRuleDeletion();
        if (!ChangeBook(b => b with { Recurring = b.Recurring.Append(rule).ToArray() }, "已新建规则。勾选「使用这条每周安排」并保存后启用。")) return;
        RefreshRuleList(rule.Id);
        RuleName.Focus();
        RuleName.SelectAll();
    }
    private static int[] ParseLessonNumbers(string text)
    {
        var numbers = new HashSet<int>();
        foreach (var part in text.Split([',', '，', ' ', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out int number) || number is < 1 or > 64)
                throw new InvalidDataException("节次请填 1 到 64 的数字，多个节次用逗号隔开。");
            numbers.Add(number);
        }
        return numbers.ToArray();
    }

    private void SaveRecurringRule()
    {
        if (SelectedRule is not { } old) { SetPlanFeedback("请先新建一条规则。"); return; }
        bool applied = ChangeBook(b =>
        {
            bool fixedTime = RuleKind.SelectedIndex == 1;
            Guid? profile = old.ProfileId ?? ViewSource?.ProfileId;
            if (!fixedTime && old.ProfileId is not null && ViewSource is not null && old.ProfileId != ViewSource.ProfileId)
                throw new InvalidDataException("请切回原档案再修改这条规则，或在当前档案中新建规则。");
            if (!fixedTime && old.ProfileId is null && _ruleDrafts.GetValueOrDefault(old.Id)?.SubjectProfile is { } origin &&
                origin != ViewSource?.ProfileId)
                throw new InvalidDataException("选中的科目来自另一份课表档案。请切回原档案，或清空科目后重新选择。");
            int weekdays = SelectedWeekdays;
            if (!fixedTime && (LeadMinutes.SelectedItem is not int || TailMinutes.SelectedItem is not int))
                throw new InvalidDataException("请选择课前和课后时长。");
            // Fixed windows use weekdays only. Disabled course drafts must neither
            // block this save nor overwrite the last saved course filters.
            var filter = fixedTime ? old.Filter with { Weekdays = weekdays } :
                new RecordingRules((int)LeadMinutes.SelectedItem, (int)TailMinutes.SelectedItem, weekdays,
                AllSubjects.IsChecked == true, Subjects.SelectedItems.Cast<SubjectOption>().Select(s => s.Id).ToArray(),
                ParseLessonNumbers(Numbers.Text));
            if (!fixedTime && !filter.AllSubjects && profile is null && RuleEnabled.IsChecked == true)
                throw new InvalidDataException("科目筛选需要先连接学校课表；可以先保存停用草稿。");
            var rule = old with { Name = RuleName.Text.Trim(), Enabled = RuleEnabled.IsChecked == true, Filter = filter,
                ProfileId = fixedTime ? null : profile, From = RuleFrom.SelectedDate is { } from ? DateOnly.FromDateTime(from) : null,
                Until = RuleUntil.SelectedDate is { } until ? DateOnly.FromDateTime(until) : null,
                FixedStart = fixedTime ? ParseTime(RuleStart.Text) : null, FixedEnd = fixedTime ? ParseTime(RuleEnd.Text) : null,
                UseDefaultExclusions = fixedTime ? old.UseDefaultExclusions : UseExclusions.IsChecked == true };
            return b with { Recurring = b.Recurring.Select(r => r.Id == rule.Id ? rule : r).ToArray() };
        }, "已保存每周安排。");
        if (!applied) return;
        _ruleDrafts.Remove(old.Id);
        RefreshRuleList(old.Id);
    }
    private void RebuildPlans()
    {
        _plans = _today is { } date ? CalendarRecordingPlanner.Build(_book, date, _source?.Date == date ? _source : null) : [];
    }
    private void ObserveCalendar(SchoolClockFrame frame)
    {
        var reading = _clock.Read(Elapsed);
        if (!reading.Fresh || reading.Now is not { } now) return;
        var date = DateOnly.FromDateTime(now.Date);
        if (_today != date || _bridgeInstance != frame.BridgeInstanceId)
        {
            _today = date; _bridgeInstance = frame.BridgeInstanceId; _forecast = null; _calendarGeneration++;
            if (_followToday || _viewDate is null || _viewDate < date || _viewDate > date.AddDays(30)) SetViewDate(date, true);
        }
        if (_viewDate is null) SetViewDate(date, true);
        PlanDate.DisplayDateStart = date.ToDateTime(TimeOnly.MinValue);
        PlanDate.DisplayDateEnd = date.AddDays(30).ToDateTime(TimeOnly.MinValue);
        if (_source is not null && _writable) _book = CalendarRecordingPlanner.BindDefaultSubjects(_book, _source);
        RebuildPlans();
        if (_viewDate != _today && _forecast is null && !_calendarReading && reading.CanStart) _ = ReadCalendarAsync();
    }
    private void SetViewDate(DateOnly date, bool follow)
    {
        if (_viewDate != date)
        {
            if (AutomaticFeedbackText.Text == ChangedSkipNotice) SetAutomaticFeedback(null);
            RealSkip.CancelPress();
            RealSkipDay.CancelPress();
            Plans.SelectedItem = null;
            var previous = _viewDate;
            _viewDate = date;
            if (previous is { } oldDate)
            {
                RememberDatedDraft(oldDate);
                _datedViews[oldDate] = (_editingDated, DatedEditor.IsExpanded);
                _datedViews.Remove(date, out var view);
                LoadDatedDraft(date, view.Id);
                DatedEditor.IsExpanded = view.Expanded;
            }
        }
        _followToday = follow; _forecast = null; _calendarGeneration++;
        _setting = true; PlanDate.SelectedDate = date.ToDateTime(TimeOnly.MinValue); PlanDate.DisplayDate = date.ToDateTime(TimeOnly.MinValue); _setting = false;
        PopulateSubjects(); Render();
    }
    private void ReturnToTodayClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || !BrowsingOtherDate || _clock.Read(Elapsed) is not { CanStart: true, Now: { } now } ||
            _today is not { } today || DateOnly.FromDateTime(now.Date) != today) return;
        AutoSections.SelectedIndex = 0;
        SetViewDate(today, true);
        DayScroll.ScrollToTop();
        TodayButton.Focus();
    }

    private async void PlanDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _setting || PlanDate.SelectedDate is not { } date) return;
        SetViewDate(DateOnly.FromDateTime(date), DateOnly.FromDateTime(date) == _today);
        await ReadCalendarAsync(true);
    }
    private async void RelativeDayClicked(object sender, RoutedEventArgs e)
    {
        if (_clock.Read(Elapsed) is not { CanStart: true, Now: { } now }) return;
        int offset = int.Parse((string)((Button)sender).CommandParameter);
        SetViewDate(DateOnly.FromDateTime(now.Date).AddDays(offset), offset == 0); await ReadCalendarAsync(true);
    }
    private TimeSpan _calendarRetry;
    private async Task ReadCalendarAsync(bool force = false)
    {
        if (_calendarReading || _shutdown || _viewDate is not { } date || date == _today || !_clock.Read(Elapsed).CanStart || !force && Elapsed < _calendarRetry) return;
        _calendarReading = true; int generation = _calendarGeneration;
        try
        {
            DateStatus.Text = $"{date:yyyy-MM-dd} · 正在读取预计课表…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var response = await HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, Guid.NewGuid(), "classisland.day-plan", 8000, SchoolDate: date), deadline.Token);
            if (_shutdown || generation != _calendarGeneration) return;
            var forecast = response.Forecast;
            if (response.Outcome != "Succeeded" || forecast is null) throw new InvalidDataException(response.Message);
            if (!forecast.Forecast || forecast.BridgeInstanceId != _bridgeInstance || forecast.SchoolDate != _today || forecast.RequestedDate != date)
                throw new InvalidDataException("学校日期或连接已变化，请重新读取。");
            _forecast = forecast;
            if (_writable) _book = CalendarRecordingPlanner.BindDefaultSubjects(_book, forecast.Schedule);
            PopulateSubjects(); Save(); Render();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or JsonException)
        {
            if (_shutdown || generation != _calendarGeneration) return;
            _forecast = null; Render(); DateStatus.Text = $"{date:yyyy-MM-dd} · 预计课表暂不可用：{error.Message}";
        }
        finally
        {
            _calendarReading = false;
            if (generation == _calendarGeneration) _calendarRetry = Elapsed + TimeSpan.FromSeconds(10);
            else
            {
                // A date selected during this read needs its own query, not the old date's cooldown.
                _calendarRetry = TimeSpan.Zero;
                if (!_shutdown) _ = ReadCalendarAsync();
            }
        }
    }
    private void OnlyExplicitClicked(object sender, RoutedEventArgs e)
    {
        if (_viewDate is not { } date || ViewSource is not { ProfileId: var profile } || profile == Guid.Empty) return;
        ChangeBook(b => b with { Days = b.Days.Where(d => d.Date != date || d.ProfileId != profile)
            .Append(new(date, profile, OnlyExplicit.IsChecked == true)).ToArray() }, "当天周期规则继承方式已保存。");
    }
    private void PlanSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _refreshingPlans) return;
        RefreshDayOverride();
        RefreshSubjectActions();
        if (_viewDate is not { } date || Plans.SelectedItem is not PlanRow { Number: 0 } row) return;
        var item = _book.Dated.FirstOrDefault(d => d.Date == date && row.Key == $"fixed/{d.Id:N}/{date:yyyy-MM-dd}");
        // Browsing a course or a recurring fixed window must never turn an edit into an insert.
        if (item is null) return;
        DatedEditor.IsExpanded = true;
        if (item.Id == _editingDated) return;
        RememberDatedDraft(date);
        LoadDatedDraft(date, item.Id);
    }

    private void RememberDatedDraft(DateOnly date)
    {
        if (!_datedDeleted) _datedDrafts[(date, _editingDated)] = new(DatedName.Text, DatedStart.Text, DatedEnd.Text);
    }

    private DatedRecording? EditedSlot => _book.Dated.FirstOrDefault(d => d.Id == _editingDated && d.Date == _viewDate);

    private void LoadDatedDraft(DateOnly date, Guid? id)
    {
        _datedDeleted = false;
        _editingDated = id;
        _datedDrafts.Remove((date, id), out var draft);
        var item = EditedSlot;
        DatedName.Text = draft?.Name ?? item?.Name ?? "单次录课";
        DatedStart.Text = draft?.Start ?? item?.Start.ToString("HH:mm") ?? "10:00";
        DatedEnd.Text = draft?.End ?? item?.End.ToString("HH:mm") ?? "10:40";
        RefreshDatedTarget();
    }

    private void RefreshDatedTarget()
    {
        var item = EditedSlot;
        DatedTarget.Text = _viewDate is null ? "请选择录课日期。" :
            _datedDeleted ? "已删除。请选择已有时段或点「新时段」。" :
            item is not null ? $"正在修改 · {item.Name} · {item.Date:yyyy-MM-dd} {item.Start:HH:mm}–{item.End:HH:mm}" :
            _editingDated is not null ? "原时段已变更或删除，请重新选择。" : $"新增时段 · {_viewDate:yyyy-MM-dd}";
        NewDated.IsEnabled = _writable && (_editingDated is not null || _datedDeleted);
        DatedName.IsEnabled = DatedStart.IsEnabled = DatedEnd.IsEnabled = !_datedDeleted;
        SaveDated.Content = _editingDated is null ? "保存新时段" : "保存修改";
        SaveDated.IsEnabled = _writable && !_datedDeleted && _viewDate is not null && (_editingDated is null || item is not null);
        DeleteDated.IsEnabled = _writable && item is not null;
    }

    private void NewDatedClicked(object sender, RoutedEventArgs e)
    {
        if (_viewDate is not { } date) return;
        Plans.SelectedItem = null;
        if (_editingDated is not null) RememberDatedDraft(date);
        LoadDatedDraft(date, null);
        DatedName.Focus();
        DatedName.SelectAll();
    }

    private void SaveDatedClicked(object sender, RoutedEventArgs e)
    {
        if (_viewDate is not { } date) { SetPlanFeedback("请先选择录课日期。"); return; }
        if (_datedDeleted) return;
        var editing = _editingDated;
        Guid id = editing ?? Guid.NewGuid();
        if (!ChangeBook(b =>
        {
            if (editing is not null && !b.Dated.Any(d => d.Id == id && d.Date == date))
                throw new InvalidDataException("原时段已变更或删除，请重新选择。");
            var slot = new DatedRecording(id, DatedName.Text.Trim(), date, ParseTime(DatedStart.Text), ParseTime(DatedEnd.Text));
            return b with { Dated = editing is null ? [.. b.Dated, slot] : b.Dated.Select(d => d.Id == id ? slot : d).ToArray() };
        }, "指定日期的固定时段已保存。")) { RefreshDatedTarget(); return; }
        LoadDatedDraft(date, id);
    }

    private void DeleteDatedClicked(object sender, RoutedEventArgs e)
    {
        if (EditedSlot is not { } item) return;
        if (!ChangeBook(b => b with { Dated = b.Dated.Where(d => d.Id != item.Id).ToArray() }, "单日固定时段已删除。")) return;
        // A second tap after deletion must not create a default slot or submit a parked draft.
        _editingDated = null;
        _datedDeleted = true;
        DatedName.Text = DatedStart.Text = DatedEnd.Text = "";
        RefreshDatedTarget();
    }
    private void ExclusionsClicked(object sender, RoutedEventArgs e) => ChangeBook(b => b with {
        ExcludedNames = ExcludedNames.Text.Split(['\r', '\n', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CalendarRecordingPlanner.NormalizeSubject).Distinct().ToArray(), Subjects = b.Subjects.Where(s => s.Explicit).ToArray() }, "默认排除已保存；明确设置的科目例外继续保留。");
    private void PauseThroughClicked(object sender, RoutedEventArgs e) => ChangeBook(b => b with {
        PauseThrough = PauseThrough.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null }, "暂停日期已保存（包含该日），留空表示恢复。");
}
