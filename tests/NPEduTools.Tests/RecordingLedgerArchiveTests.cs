using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed class RecordingLedgerArchiveTests : IDisposable
{
    private static readonly DateOnly Today = new(2031, 4, 7);
    private readonly string _root = Directory.CreateTempSubdirectory("recording-retention-").FullName;
    private string PathName => Path.Combine(_root, "recording-executions.json");
    private string Backups => Path.Combine(_root, "recording-archives");
    public void Dispose() => Directory.Delete(_root, true);

    private static PlannedRecording Plan(DateOnly date, int hour = 10, Guid? id = null) =>
        Assert.Single(CalendarRecordingPlanner.Build(RecordingPlanBook.Create() with
        {
            Recurring = [], Dated = [new(id ?? Guid.NewGuid(), "单次", date, new(hour, 0), new(hour, 40))]
        }, date, null));

    private static RecordingExecution Entry(DateOnly date, string phase = "Recorded")
    {
        var start = new DateTimeOffset(date.ToDateTime(new(10, 0)), TimeSpan.Zero);
        return new($"fixed/{Guid.NewGuid():N}/{date:yyyy-MM-dd}", Guid.Empty, date, true,
            start, start.AddMinutes(40), "单次", Guid.NewGuid(), phase, "测试");
    }

    private RecordingExecutionLedger Open(RecordingLedgerDocument? doc = null)
    {
        if (doc is not null) File.WriteAllBytes(PathName, JsonSerializer.SerializeToUtf8Bytes(doc));
        var ledger = new RecordingExecutionLedger(PathName);
        ledger.Load();
        return ledger;
    }

    [Fact]
    public void Full_day_keeps_all_markers_until_the_next_school_date_then_archives_once()
    {
        var entries = Enumerable.Range(0, 4095).Select(_ => Entry(Today)).ToArray();
        var ledger = Open(new(1, entries, Today));
        var last = Plan(Today);
        ledger.Add(Guid.Empty, Today, last, "Missed", "已结束");
        Assert.Throws<InvalidDataException>(() => ledger.Add(Guid.Empty, Today, Plan(Today), "Starting", ""));
        Assert.Equal(4096, ledger.Document.Entries.Length);
        Assert.True(ledger.Contains(Guid.Empty, last));
        var tomorrow = Today.AddDays(1);
        var fresh = Plan(tomorrow);
        ledger.Add(Guid.Empty, tomorrow, fresh, "Recording", "", recordingRoot: _root);
        Assert.Equal(4096, JsonSerializer.Deserialize<RecordingLedgerDocument>(
            File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups, "*.json"))))!.Entries.Length);
        var restarted = Open();
        Assert.Equal(21, restarted.Document.Entries.Length);
        Assert.Equal(Today, restarted.Document.SkipDate);
        Assert.True(restarted.Contains(Guid.Empty, fresh));
        Assert.True(restarted.Contains(Guid.Empty, Plan(Today)));
        Assert.NotNull(restarted.RecoveryHint(restarted.Document.Entries.Last()));
        Assert.Equal("Interrupted", restarted.Document.Entries.Last().Phase);
    }

    [Fact]
    public void Archiving_preserves_unresolved_evidence_current_day_and_undo_history()
    {
        var old = Today.AddDays(-1);
        var hint = Entry(old, "Unconfirmed");
        var pending = Entry(old, "Interrupted");
        var skipped = Entry(Today, "Skipped");
        RestoredRecordingSkip Restore(DateOnly d) => new(Entry(d, "Skipped") with
            { SkipReceipt = new(new string('a', 64), Guid.NewGuid()) }, new(d.ToDateTime(new(8, 0)), TimeSpan.Zero));
        var ledger = Open(new(1, [hint, pending, skipped, .. Enumerable.Range(0, 21).Select(_ => Entry(old))], Today)
        {
            ExpectedRecoveryDirectories = new() { [hint.SessionId] = "parts" },
            RestoredSkips = [Restore(old), Restore(Today)]
        });
        Assert.Equal(2, ledger.Status(Today).Archivable);
        Assert.Equal(2, ledger.Archive(Today));
        var reloaded = Open();
        Assert.Equal("parts", reloaded.RecoveryHint(hint));
        Assert.Contains(pending, reloaded.Document.Entries);
        Assert.Equal("Skipped", reloaded.Status(Today).FixedPhases[skipped.Key]);
        Assert.Equal(Today, Assert.Single(reloaded.Document.RestoredSkips!).Skipped.Date);
        Assert.Equal(0, reloaded.Archive(Today));
    }

    [Fact]
    public void Backup_failure_never_replaces_the_live_document()
    {
        var ledger = Open(new(1, Enumerable.Range(0, 22).Select(_ => Entry(Today.AddDays(-1))).ToArray()));
        var before = File.ReadAllBytes(PathName);
        File.WriteAllText(Backups, "blocked");
        Assert.ThrowsAny<IOException>(() => ledger.Archive(Today));
        Assert.Equal(before, File.ReadAllBytes(PathName));
        Assert.Equal(22, ledger.Document.Entries.Length);
    }

    [Fact]
    public void Automatic_backup_failure_warns_but_does_not_consume_the_remaining_capacity()
    {
        var ledger = Open(new(1, Enumerable.Range(0, 3072).Select(_ => Entry(Today.AddDays(-1))).ToArray()));
        File.WriteAllText(Backups, "blocked");
        var entry = ledger.Add(Guid.Empty, Today, Plan(Today), "Starting", "开始");
        Assert.True(ledger.Status(Today).ArchiveFailed);
        ledger.Update(entry.SessionId, "Recorded");
        Assert.Equal(3073, Open().Document.Entries.Length);
        File.Delete(Backups);
        Assert.True(ledger.Archive(Today) > 0);
        Assert.False(ledger.Status(Today).ArchiveFailed);
        Assert.Equal("Recorded", Open().Document.Entries.Last().Phase);
    }

    [Fact]
    public void Near_byte_limit_retains_room_for_final_receipt_and_blocks_unfunded_starts()
    {
        var template = Entry(Today) with { Reason = new string('x', 2000) };
        int size = JsonSerializer.SerializeToUtf8Bytes(template).Length + 1;
        int count = (RecordingContract.LedgerByteLimit - 68000) / size;
        var ledger = Open(new(1, Enumerable.Range(0, count).Select(_ => Entry(Today) with { Reason = template.Reason }).ToArray()));
        var started = ledger.Add(Guid.Empty, Today, Plan(Today), "Starting", "开始", recordingRoot: _root);
        ledger.Update(started.SessionId, "Recorded", new string('甲', 2000),
            new("Saved", "", OutputFile: new string('乙', 2048), RecoveryDirectory: new string('丙', 2048)));
        Assert.Throws<InvalidDataException>(() => ledger.Add(Guid.Empty, Today, Plan(Today), "Starting", "开始"));
        Assert.Equal("Recorded", Open().Document.Entries.Last().Phase);
    }

    [Theory]
    [InlineData("Recorded")] [InlineData("Skipped")] [InlineData("Recording")] [InlineData("Unconfirmed")]
    public void Retiming_keeps_identity_but_adding_a_slot_gets_an_independent_key(string phase)
    {
        var ledger = Open();
        var id = Guid.NewGuid();
        var original = Plan(Today, 10, id);
        ledger.Add(Guid.Empty, Today, original, phase, "测试");
        foreach (int hour in new[] { 8, 14 })
        {
            Assert.True(ledger.Contains(Guid.Empty, Plan(Today, hour, id)));
            Assert.False(ledger.Contains(Guid.Empty, Plan(Today, hour)));
        }
        Assert.Equal(phase, ledger.Status(Today).FixedPhases[original.Key]);
    }

    [Theory]
    [InlineData(120, 60, 2)] [InlineData(120, 60, 9999)] [InlineData(1, 0.5, 2)]
    [InlineData(120, double.NaN, 2)] [InlineData(double.PositiveInfinity, 120, 2)]
    public void Merge_rejects_short_or_invalid_results(double expected, double actual, int parts)
    {
        Assert.Throws<InvalidDataException>(() => RecordingMergeCheck.RequireDuration(expected, actual, 8, parts));
        RecordingMergeCheck.RequireDuration(120.042, 120, 8, 2);
    }
}
