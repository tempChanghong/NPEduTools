using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NPEduTools.Contracts;

namespace NPEduTools.Core;

public sealed record RecurringRecordingRule(Guid Id, string Name, bool Enabled, RecordingRules Filter,
    Guid? ProfileId = null, DateOnly? From = null, DateOnly? Until = null,
    TimeOnly? FixedStart = null, TimeOnly? FixedEnd = null, bool UseDefaultExclusions = true)
{
    // Only records the origin of inactive subject IDs. Fixed times never depend on a timetable.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DormantSubjectProfileId { get; init; }

    public bool IsFixed => FixedStart is not null;
    public override string ToString() => $"{(Enabled ? "●" : "○")} {Name} · {(IsFixed ? "固定时段" : "跟随课表")}";
}
public sealed record DatedRecording(Guid Id, string Name, DateOnly Date, TimeOnly Start, TimeOnly End, bool Enabled = true);
public sealed record LessonDateOverride(Guid Id, Guid ProfileId, DateOnly Date, int Number,
    DateTimeOffset OriginalStart, DateTimeOffset OriginalEnd, string Subject, string Mode,
    int BeforeMinutes = 2, int AfterMinutes = 5);
public sealed record RecordingDayPolicy(DateOnly Date, Guid ProfileId, bool OnlyExplicit);
public sealed record SubjectPreference(Guid ProfileId, Guid SubjectId, bool Allow, bool Explicit = true);
public sealed record RecordingPlanBook(int Version, RecurringRecordingRule[] Recurring, DatedRecording[] Dated,
    LessonDateOverride[] Overrides, RecordingDayPolicy[] Days, string[] ExcludedNames,
    SubjectPreference[] Subjects, DateOnly? PauseThrough = null, int DefaultExclusionsRevision = 1)
{
    public static readonly string[] DefaultExcluded = ["心理", "体育", "书法", "体育(室内)", "选修课", "班会", "技术", "艺术", "美术", "音乐",
        "物理(实验)", "化学(实验)", "生物(实验)", "晨测", "周测", "早读", "午自习", "报告厅活动"];
    public static RecordingPlanBook Create() => new(1, [new(Guid.NewGuid(), "默认课程", true, new())], [], [], [], [.. DefaultExcluded], [], DefaultExclusionsRevision: 2);

    public string? PauseReason(DateOnly date) => PauseThrough is { } until && date <= until
        ? $"暂停至 {until:yyyy-MM-dd}（含）" : null;
}

public static class CalendarRecordingPlanner
{
    public static string NormalizeSubject(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC).Trim(), @"\s*([()])\s*", "$1");
    public static string? ValidateRuleName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "请填写规则名称。" :
        name.Length > 80 ? "规则名称最多 80 个字符。" : null;

    public static string? Validate(RecordingPlanBook book)
    {
        if (book.Version != 1 || book.DefaultExclusionsRevision is < 1 or > 2 || book.Recurring is null or { Length: > 64 } || book.Dated is null or { Length: > 256 } ||
            book.Overrides is null or { Length: > 512 } || book.Days is null or { Length: > 256 } ||
            book.ExcludedNames is null or { Length: > 128 } || book.Subjects is null or { Length: > 1024 }) return "计划格式或数量无效。";
        var ruleIds = new HashSet<Guid>();
        foreach (var rule in book.Recurring)
        {
            if (rule is null || rule.Id == Guid.Empty || !ruleIds.Add(rule.Id) || rule.Filter is null ||
                rule.ProfileId == Guid.Empty || rule.Filter.SubjectIds?.Contains(Guid.Empty) == true)
                return "每周安排的数据无效。";
            if (ValidateRuleName(rule.Name) is { } nameError) return nameError;
            if (RecordingPlanner.Validate(rule.Filter) is { } filterError) return filterError;
            if (rule.From > rule.Until) return "结束日期不能早于生效日期。";
            if ((rule.FixedStart is null) != (rule.FixedEnd is null) || rule.FixedStart >= rule.FixedEnd)
                return "固定时段的开始和结束时间必须在同一天，且结束时间晚于开始时间。";
        }
        if (book.Dated.Any(r => r is null || r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80 || r.End <= r.Start) ||
            book.Dated.Select(r => r.Id).Distinct().Count() != book.Dated.Length) return "指定日期时段无效。";
        if (book.Overrides.Any(o => o is null || o.Id == Guid.Empty || o.ProfileId == Guid.Empty || o.Number is < 1 or > 64 ||
            o.Mode is not ("Include" or "Exclude") || RecordingPlanner.ValidateMargins(o.BeforeMinutes, o.AfterMinutes) is not null ||
            o.OriginalEnd <= o.OriginalStart || o.OriginalStart.Offset != TimeSpan.Zero || o.OriginalEnd.Offset != TimeSpan.Zero ||
            DateOnly.FromDateTime(o.OriginalStart.Date) != o.Date || DateOnly.FromDateTime(o.OriginalEnd.Date) != o.Date ||
            o.Subject is null or { Length: > 256 }) ||
            book.Overrides.Select(o => (o.Date, o.ProfileId, o.Number)).Distinct().Count() != book.Overrides.Length)
            return "单日课程覆盖无效或重复。";
        if (book.Days.Any(d => d is null || d.ProfileId == Guid.Empty) ||
            book.Days.Select(d => (d.Date, d.ProfileId)).Distinct().Count() != book.Days.Length ||
            book.Subjects.Any(s => s is null || s.SubjectId == Guid.Empty || s.ProfileId == Guid.Empty) ||
            book.Subjects.Select(s => (s.ProfileId, s.SubjectId)).Distinct().Count() != book.Subjects.Length ||
            book.ExcludedNames.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > 100)) return "日期或科目设置无效。";
        return null;
    }
    public static RecordingPlanBook BindDefaultSubjects(RecordingPlanBook book, DaySchedule day)
    {
        if (day.ProfileId == Guid.Empty) return book;
        var excluded = book.ExcludedNames.Select(NormalizeSubject).ToHashSet(StringComparer.Ordinal);
        var added = day.Lessons.Where(l => l.SubjectId != Guid.Empty && excluded.Contains(NormalizeSubject(l.Subject)) &&
            !book.Subjects.Any(p => p.ProfileId == day.ProfileId && p.SubjectId == l.SubjectId))
            .DistinctBy(l => l.SubjectId).Select(l => new SubjectPreference(day.ProfileId, l.SubjectId, false, false)).ToArray();
        return added.Length == 0 || book.Subjects.Length >= 1024 ? book : book with { Subjects = book.Subjects.Concat(added.Take(1024 - book.Subjects.Length)).ToArray() };
    }
    private static bool Allowed(RecordingPlanBook book, RecurringRecordingRule rule, Guid profile, LessonSlot lesson)
    {
        var choice = book.Subjects.FirstOrDefault(s => s.ProfileId == profile && s.SubjectId == lesson.SubjectId);
        if (choice is { Explicit: true }) return choice.Allow;
        if (!rule.UseDefaultExclusions) return true;
        return choice?.Allow ?? !book.ExcludedNames.Any(n => NormalizeSubject(n) == NormalizeSubject(lesson.Subject));
    }
    private static bool OnDate(RecurringRecordingRule r, DateOnly date) => r.Enabled &&
        (r.Filter.Weekdays & (1 << (int)date.DayOfWeek)) != 0 && (r.From is null || date >= r.From) && (r.Until is null || date <= r.Until);
    private static bool MatchesLesson(RecurringRecordingRule r, Guid profile, LessonSlot lesson) =>
        !r.IsFixed && (r.ProfileId is null || r.ProfileId == profile) &&
        (r.Filter.LessonNumbers is not { Length: > 0 } || r.Filter.LessonNumbers.Contains(lesson.Number)) &&
        (r.Filter.AllSubjects || r.ProfileId == profile && r.Filter.SubjectIds?.Contains(lesson.SubjectId) == true);

    private static bool Overlaps(LessonDateOverride bound, LessonSlot lesson) =>
        bound.OriginalStart < lesson.End && lesson.Start < bound.OriginalEnd;

    // Use stored margins, never the fitted window: a neighbouring lesson can move again.
    public static (int Before, int After)[] DayMarginOptions(RecordingPlanBook book, DaySchedule source, LessonSlot lesson)
    {
        var bound = book.Overrides.FirstOrDefault(o => o.Date == source.Date && o.ProfileId == source.ProfileId && o.Number == lesson.Number);
        // Excluding a lesson requires no margin choice. Its placeholder values must not resolve a conflict.
        if (bound is { Mode: "Include" } && Overlaps(bound, lesson)) return [(bound.BeforeMinutes, bound.AfterMinutes)];
        return book.Recurring.Where(r => OnDate(r, source.Date) && MatchesLesson(r, source.ProfileId, lesson) &&
                Allowed(book, r, source.ProfileId, lesson))
            .Select(r => (r.Filter.BeforeMinutes, r.Filter.AfterMinutes)).Distinct().ToArray();
    }

    public static PlannedRecording[] Build(RecordingPlanBook book, DateOnly date, DaySchedule? source)
    {
        if (Validate(book) is { } error) throw new InvalidDataException(error);
        if (source is not null && source.Date != date) throw new InvalidDataException("课表日期与计划日期不一致。");
        bool only = book.Days.Any(d => d.Date == date && d.ProfileId == source?.ProfileId && d.OnlyExplicit);
        string? pause = book.PauseReason(date);
        var rows = new List<PlannedRecording>();
        var rules = book.Recurring.Where(r => OnDate(r, date)).ToArray();
        var overrides = book.Overrides.Where(o => o.Date == date && o.ProfileId == source?.ProfileId).ToArray();
        if (source is not null)
        {
            var basePlans = RecordingPlanner.Build(source, new());
            foreach (var p in basePlans)
            {
                var lesson = p.Lesson;
                var bound = overrides.FirstOrDefault(o => o.Number == lesson.Number);
                bool mapped = bound is not null && Overlaps(bound, lesson);
                var matching = rules.Where(r => MatchesLesson(r, source.ProfileId, lesson)).ToArray();
                var allowed = matching.Where(r => Allowed(book, r, source.ProfileId, lesson)).ToArray();
                bool selected = !only && allowed.Length != 0;
                bool conflict = false;
                string reason = matching.Length != 0 && allowed.Length == 0 ? "科目已排除" : only ? "本日仅执行明确安排" : "未匹配周期规则";
                int before = allowed.FirstOrDefault()?.Filter.BeforeMinutes ?? 2, after = allowed.FirstOrDefault()?.Filter.AfterMinutes ?? 5;
                string sources = string.Join("、", allowed.Select(r => r.Name));
                if (selected)
                {
                    conflict = allowed.Any(r => r.Filter.BeforeMinutes != before || r.Filter.AfterMinutes != after);
                    reason = conflict ? "多条周期规则的余量不同，请统一或设置单日覆盖" : "周期规则已纳入";
                }
                if (bound is not null)
                {
                    if (!mapped) { selected = false; conflict = true; reason = "课程时段已改变，需重新确认单日安排"; }
                    else
                    {
                        selected = bound.Mode == "Include"; conflict = false;
                        before = bound.BeforeMinutes; after = bound.AfterMinutes; sources = "指定日期安排";
                        reason = selected ? "单日明确录制（覆盖周期及默认排除）" : "单日明确不录";
                        if (bound.Subject != lesson.Subject)
                            reason = $"{bound.Subject} → {lesson.Subject} · 沿用本节{(selected ? "录制" : "不录")}安排";
                        if (bound.OriginalStart != lesson.Start || bound.OriginalEnd != lesson.End) reason += "；上课时间已变化";
                    }
                }
                if (!source.Enabled || !lesson.Enabled) { selected = false; reason = !source.Enabled ? "课表未启用" : "课程停用或科目未定义"; }
                if (pause is not null) { selected = false; reason = pause; }
                rows.Add(p with { Start = lesson.Start.AddMinutes(-before), End = lesson.End.AddMinutes(after), Selected = selected,
                    Conflict = conflict, Reason = reason, Sources = sources, OverlapNotice = "" });
            }
            foreach (var missing in overrides.Where(o => source.Lessons.All(l => l.Number != o.Number)))
                rows.Add(new($"review/{missing.Id}", new(missing.Number, Guid.Empty, missing.Subject, missing.OriginalStart, missing.OriginalEnd, false),
                    missing.OriginalStart, missing.OriginalEnd, false, true, "原课程已不存在，需复核或清除单日安排", Sources: "待复核"));
        }
        foreach (var rule in rules.Where(r => r.IsFixed))
            rows.Add(Fixed(rule.Id, rule.Name, date, rule.FixedStart!.Value, rule.FixedEnd!.Value,
                pause ?? (only ? "本日仅执行明确安排" : null), "周期固定时段"));
        foreach (var item in book.Dated.Where(d => d.Date == date && d.Enabled))
            rows.Add(Fixed(item.Id, item.Name, date, item.Start, item.End, pause, "指定日期固定时段"));
        return RecordingPlanner.ResolveOverlaps(RecordingPlanner.FitCourseWindows(rows.OrderBy(p => p.Start).ToArray()));
    }
    private static PlannedRecording Fixed(Guid id, string name, DateOnly date, TimeOnly start, TimeOnly end, string? blocked, string source)
    {
        var a = new DateTimeOffset(date.ToDateTime(start), TimeSpan.Zero); var b = new DateTimeOffset(date.ToDateTime(end), TimeSpan.Zero);
        return new($"fixed/{id:N}/{date:yyyy-MM-dd}", new(0, Guid.Empty, name, a, b, true), a, b, blocked is null, false,
            blocked ?? "按学校时间执行，不使用科目排除或课前课后余量", true, source);
    }
}

public sealed class RecordingPlanBookStore(string path)
{
    public bool Migrated { get; private set; }
    public bool DefaultExclusionsUpdated { get; private set; }
    public RecordingPlanBook Read(PreviewState? legacy = null)
    {
        if (!File.Exists(path))
        {
            if (legacy is null) return RecordingPlanBook.Create();
            Migrated = true;
            return RecordingPlanBook.Create() with { Recurring = [new(Guid.NewGuid(), "旧规则草稿（核对后启用）", false, legacy.Rules, UseDefaultExclusions: false)] };
        }
        if (new FileInfo(path).Length > 512 * 1024) throw new InvalidDataException("录课计划文件过大，原文件已保留。");
        var book = JsonSerializer.Deserialize<RecordingPlanBook>(File.ReadAllText(path)) ?? throw new InvalidDataException("计划为空。");
        if (CalendarRecordingPlanner.Validate(book) is { } error) throw new InvalidDataException(error + "原文件已保留。");
        DefaultExclusionsUpdated = false;
        if (book.DefaultExclusionsRevision == 1)
        {
            // Upgrade untouched old defaults once, without adding exclusions to
            // a user's custom list or overriding explicit subject/date choices.
            var oldDefaults = RecordingPlanBook.DefaultExcluded.Where(n => n != "周测").ToHashSet(StringComparer.Ordinal);
            DefaultExclusionsUpdated = oldDefaults.SetEquals(book.ExcludedNames.Select(CalendarRecordingPlanner.NormalizeSubject));
            book = book with { DefaultExclusionsRevision = 2,
                ExcludedNames = DefaultExclusionsUpdated ? [.. book.ExcludedNames, "周测"] : book.ExcludedNames };
        }
        return book;
    }
    public void Save(RecordingPlanBook book)
    {
        if (CalendarRecordingPlanner.Validate(book) is { } error) throw new InvalidDataException(error);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(book);
        if (bytes.Length > 512 * 1024) throw new InvalidDataException("录课计划文件超过大小限制。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".tmp", bytes); File.Move(path + ".tmp", path, true);
    }
}
