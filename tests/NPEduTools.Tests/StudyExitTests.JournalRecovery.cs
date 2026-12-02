using NPEduTools.Contracts;

namespace NPEduTools.Tests;

public sealed partial class StudyExitTests
{
    [Fact]
    public async Task Damaged_older_exit_event_does_not_block_a_later_receipt_or_change_the_original()
    {
        await using var fixture = new Fixture();
        Guid eventId = StartAndTimeOut(fixture);
        string damaged = Path.Combine(fixture.Folder, "exit", Guid.NewGuid().ToString("N") + ".exit");
        byte[] original = [0, 1, 2, 3];
        File.WriteAllBytes(damaged, original);
        File.SetCreationTimeUtc(damaged, DateTime.UtcNow.AddDays(-1));

        Assert.Equal(eventId.ToString(), fixture.Guard.PendingExit()?.Metadata["eventId"]?.GetValue<string>());
        Assert.Equal("EXIT_JOURNAL_UNAVAILABLE", fixture.Guard.Snapshot().AuditError);
        fixture.Guard.ExitStored(eventId);
        Assert.Null(fixture.Guard.PendingExit());
        Assert.Equal("EXIT_JOURNAL_UNAVAILABLE", fixture.Guard.Snapshot().AuditError);
        Assert.Equal(original, File.ReadAllBytes(damaged));
    }

    [Fact]
    public async Task Locked_exit_event_recovers_by_original_number_after_the_file_is_released()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = new Fixture();
        Guid older = StartAndTimeOut(fixture);
        string path = Path.Combine(fixture.Folder, "exit", older.ToString("N") + ".exit");
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        var earlier = fixture.Journal.Next("scope")!;
        var nextMetadata = earlier.Metadata.DeepClone().AsObject();
        Guid newer = Guid.NewGuid();
        nextMetadata["eventId"] = newer.ToString();
        fixture.Journal.Save(new StudyExitPacket("scope", nextMetadata));

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(newer.ToString(), fixture.Guard.PendingExit()?.Metadata["eventId"]?.GetValue<string>());
            Assert.Equal("EXIT_JOURNAL_UNAVAILABLE", fixture.Guard.Snapshot().AuditError);
            fixture.Guard.ExitStored(newer);
        }

        Assert.Equal(older.ToString(), fixture.Guard.PendingExit()?.Metadata["eventId"]?.GetValue<string>());
        Assert.Null(fixture.Guard.Snapshot().AuditError);
    }

    private static Guid StartAndTimeOut(Fixture fixture)
    {
        Guid id = Guid.NewGuid();
        Assert.Equal("Waiting", fixture.Guard.Begin(fixture.Begin(id)).StudyExit!.State);
        fixture.Time.Ms = 30_000;
        fixture.Guard.Tick();
        Assert.Equal("SavedLocal", fixture.Guard.Snapshot().AuditState);
        return id;
    }
}
