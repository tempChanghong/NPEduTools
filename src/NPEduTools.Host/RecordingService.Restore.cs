using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

public sealed partial class RecordingService
{
    // Extra fields are opt-in. Older clients reject unknown properties in regular status replies.
    private AutomaticRecordingState WithRestoreOptions(AutomaticRecordingState state)
    {
        if (!state.Enabled || state.SuspendedByMode || _clock.Read(Elapsed) is not { CanStart: true, Now: { } now } reading)
            return state;
        var date = DateOnly.FromDateTime(now.Date);
        var doc = _ledger.Document;
        if (state.NextState == "SkippedToday" && doc.SkipDate == date && state.SkipDate == date)
        {
            if (_automaticRecoveryUntil != 0 || Stopwatch.GetTimestamp() >= Volatile.Read(ref _appLease)) return state;
            try
            {
                var source = _clock.Schedule is { } schedule && schedule.Date == date ? schedule : null;
                var plans = CalendarRecordingPlanner.Build(ReadBook(), date, source);
                return state with { Resume = DayReview(doc, plans, source, now.AddMilliseconds(reading.AgeMs)) };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return state with { Error = "无法读取自动录课计划，请检查已保存的安排。" };
            }
        }

        // A busy day can push a future teacher skip past the recent execution list.
        if (doc.Entries.Length <= state.Recent.Length) return state;
        var older = doc.Entries.Reverse().Where(e => e.Date == date && e.SkipReceipt is not null && e.End > now &&
            !state.Recent.Any(recent => recent.SessionId == e.SessionId)).Take(64).ToArray();
        if (older.Length == 0) return state;
        int remaining = 32000 - JsonSerializer.SerializeToUtf8Bytes(state, Protocol.Json).Length - 32;
        var fitting = older.TakeWhile(e => (remaining -= JsonSerializer.SerializeToUtf8Bytes(e, Protocol.Json).Length + 1) >= 0).ToArray();
        return fitting.Length == 0 ? state : state with { OlderSkips = fitting };
    }

    private RecordingDayResume DayReview(RecordingLedgerDocument doc, PlannedRecording[] plans, DaySchedule? source,
        DateTimeOffset effective)
    {
        var profile = source?.ProfileId ?? Guid.Empty;
        var first = plans.FirstOrDefault(p => CanRecordPlan(p, source) && !RecordingWindowEnded(p, effective) && !_ledger.Contains(profile, p, plans));
        string? occurrence = first is null ? null : UpcomingTarget(first, profile);
        var target = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { doc.DayRevision, doc.SkipDate, profile, occurrence })));
        return new(target, first is null ? null : new(first.Lesson.Subject, first.Start, first.End));
    }

    // Called with the recording gate and runtime reservation held. Only future work is re-admitted.
    private HostResponse RestoreAutomatic(HostRequest request, AutomaticRecordingCommand command)
    {
        HostResponse Refuse(string message) => new(Protocol.Version, request.RequestId, "Rejected",
            "RecordingRestoreChanged", message, Recording: State, Automatic: Automatic);
        bool Available() => _valid && _enabled && _client == command.ClientId && _automaticRecoveryUntil == 0 &&
            Stopwatch.GetTimestamp() < Volatile.Read(ref _appLease) && AutomaticModeAllowsStarting();
        if (!Available()) return Refuse("自动录课暂不可用，请核对课堂模式和录课状态。");

        _clock.Accept(_snapshot(), Elapsed, 0);
        var reading = _clock.Read(Elapsed);
        if (!reading.CanStart || reading.Now is not { } now)
            return Refuse("学校时间尚未确认，请稍后重试。");
        var date = DateOnly.FromDateTime(now.Date);
        bool day = command.Action == RecordingContract.ResumeSkippedDay;
        if (day && (command.ExpectedDate != date || _ledger.Document.SkipDate != date))
            return Refuse("学校日期或今天的安排已变化，请重新核对。");
        if (!day && _ledger.Document.SkipDate == date)
            return Refuse("已跳过今天的自动录课，请先恢复今天的安排。");

        var book = ReadBook();
        _clock.Accept(_snapshot(), Elapsed, 0);
        var source = _clock.Schedule is { } schedule && schedule.Date == date ? schedule : null;
        var profile = source?.ProfileId ?? Guid.Empty;
        var plans = CalendarRecordingPlanner.Build(book, date, source);
        RecordingExecution? entry = null;
        PlannedRecording? lesson = null;
        if (!day)
        {
            entry = _ledger.Document.Entries.FirstOrDefault(e => e.SessionId == command.SessionId);
            if (entry is not { Phase: "Skipped", SkipReceipt: { } receipt } || entry.Date != date ||
                receipt.ProfileId != profile || receipt.Occurrence != command.ExpectedOccurrence)
                return Refuse("这节课的跳过记录已变化，请核对最新安排。");
            lesson = plans.FirstOrDefault(p => CanRecordPlan(p, source) && p.Key == entry.Key &&
                UpcomingTarget(p, profile) == receipt.Occurrence);
            if (lesson is null) return Refuse("课表或录课规则已变化，未恢复这节课。");
        }

        // Reading the plan may have taken time. Recheck the bridge, date and start boundary before committing.
        reading = _clock.Read(Elapsed);
        if (!Available() || !reading.CanStart || reading.Now is not { } latest ||
            DateOnly.FromDateTime(latest.Date) != date || DateOnly.FromDateTime(latest.AddMilliseconds(reading.AgeMs).Date) != date)
            return Refuse("学校时间或录课状态已变化，请重新核对。");
        var effective = latest.AddMilliseconds(reading.AgeMs);
        if (day)
        {
            if (command.ExpectedOccurrence != DayReview(_ledger.Document, plans, source, effective).Target)
                return Refuse("今天的录课安排已变化，请重新核对。");
            _ledger.SkipDate(null);
            _message = "已恢复今天的自动录课安排";
        }
        else
        {
            if (lesson!.Start <= effective) return Refuse("已到录制时段，无法恢复这节课。");
            _ledger.RestoreSkip(entry!, effective);
            _message = "已恢复这节课的自动录课安排";
        }
        SetUpcoming(plans, source, effective);
        return Reply(request) with { Message = day ? "已恢复今天的自动录课安排" : "已恢复这节课的自动录课安排" };
    }
}
