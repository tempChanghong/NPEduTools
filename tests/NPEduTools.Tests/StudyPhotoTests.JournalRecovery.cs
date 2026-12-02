using NPEduTools.Contracts;
using NPEduTools.Host;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Tests;

public sealed partial class StudyPhotoTests
{
    [Fact]
    public void An_unreadable_photo_does_not_hide_the_next_valid_entry_or_prevent_a_claim()
    {
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        string bad = Path.Combine(folder.Path, Guid.NewGuid().ToString("N") + ".photo");
        byte[] original = [21, 11, 85]; File.WriteAllBytes(bad, original);
        File.SetCreationTimeUtc(bad, Utc.UtcDateTime);
        var healthy = Packet(); journal.Save(healthy);
        var pending = journal.Next("scope", "camera", "mic", Utc);
        Assert.NotNull(pending);
        Assert.Equal(healthy.Metadata.ToJsonString(), pending.Metadata.ToJsonString());
        Assert.Equal((1, 1), journal.QueueCounts());
        Assert.True(journal.Claim(Utc, 30));
        var fresh = Packet(); journal.Save(fresh);
        journal.Remove(Guid.Parse(healthy.Metadata["eventId"]!.GetValue<string>()));
        Assert.Equal(fresh.Metadata.ToJsonString(), journal.Next("scope", "camera", "mic", Utc)!.Metadata.ToJsonString());
        Assert.Equal(original, File.ReadAllBytes(bad));
    }

    [Fact]
    public void Damaged_windows_DPAPI_packet_does_not_block_other_entries_or_change_the_original_bytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder();
        var journal = new StudyPhotoJournal(folder.Path, NpepPhotoProtection.Protect);
        var damaged = Packet(); journal.Save(damaged);
        string bad = Assert.Single(Directory.GetFiles(folder.Path, "*.photo"));
        byte[] original = File.ReadAllBytes(bad)[..16]; File.WriteAllBytes(bad, original);
        File.SetCreationTimeUtc(bad, Utc.UtcDateTime);
        var healthy = Packet(); journal.Save(healthy);
        Assert.Equal(healthy.Metadata.ToJsonString(), journal.Next("scope", "camera", "mic", Utc)!.Metadata.ToJsonString());
        Assert.Equal((1, 1), journal.QueueCounts());
        Assert.True(journal.Claim(Utc, 30));
        Assert.Throws<IOException>(() => journal.Save(damaged));
        journal.Remove(Guid.Parse(healthy.Metadata["eventId"]!.GetValue<string>()));
        Assert.Equal((0, 1), journal.QueueCounts());
        Assert.Equal(original, File.ReadAllBytes(bad));
        Assert.Null(journal.Next("other-scope", "camera", "mic", Utc));
        Assert.Equal(original, File.ReadAllBytes(bad));
    }

    [Fact]
    public void Cooldown_write_lock_recovers_in_the_same_journal_and_keeps_monotonic_hold()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        Assert.True(journal.Claim(Utc, 30));
        string cooldown = Path.Combine(folder.Path, "cooldown.json");
        byte[] original = File.ReadAllBytes(cooldown);
        clock.Ms = 30000;
        using (File.Open(cooldown, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(journal.Claim(Utc.AddSeconds(30), 30));
            Assert.Equal("PHOTO_JOURNAL_UNAVAILABLE", journal.Error);
        }
        Assert.Equal(original, File.ReadAllBytes(cooldown));
        Assert.True(journal.Claim(Utc.AddSeconds(30), 30));
        Assert.Null(journal.Error);
        clock.Ms = 59999; Assert.False(journal.Claim(Utc.AddHours(1), 30));
        clock.Ms = 60000; Assert.True(journal.Claim(Utc.AddSeconds(60), 30));
    }

    [Fact]
    public void Cooldown_read_lock_recovers_without_discarding_a_still_valid_durable_hold()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        Assert.True(new StudyPhotoJournal(folder.Path, FakeProtection, clock).Claim(Utc, 30));
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        string cooldown = Path.Combine(folder.Path, "cooldown.json");
        using (File.Open(cooldown, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(journal.Claim(Utc.AddSeconds(10), 30));
        Assert.Equal("PHOTO_JOURNAL_UNAVAILABLE", journal.Error);
        Assert.False(journal.Claim(Utc.AddSeconds(10), 30));
        Assert.Null(journal.Error);
        Assert.True(journal.Claim(Utc.AddSeconds(30), 30));
    }

    [Fact]
    public void Missing_or_rolled_back_previously_observed_cooldown_fails_closed_after_IO_recovers()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        Assert.True(journal.Claim(Utc, 30));
        string cooldown = Path.Combine(folder.Path, "cooldown.json");
        clock.Ms = 30000;
        using (File.Open(cooldown, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(journal.Claim(Utc.AddSeconds(30), 30));
        byte[] changed = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Utc.AddMinutes(-10));
        File.WriteAllBytes(cooldown, changed);
        Assert.False(journal.Claim(Utc.AddMinutes(1), 30));
        Assert.Equal("PHOTO_JOURNAL_DAMAGED", journal.Error);
        Assert.Equal(changed, File.ReadAllBytes(cooldown));
    }

    [Fact]
    public void Explicit_revocation_blocks_delivery_and_new_claims_until_locked_entries_are_erased()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        journal.Save(Packet());
        string file = Assert.Single(Directory.GetFiles(folder.Path, "*.photo"));
        journal.Save(Packet());
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(journal.Clear);
            Assert.Null(journal.Next("scope", "camera", "mic", Utc));
            Assert.False(journal.Claim(Utc, 30));
            Assert.Equal("PHOTO_QUEUE_UNAVAILABLE", journal.Error);
        }
        Assert.Null(journal.Next("scope", "camera", "mic", Utc));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.photo"));
        Assert.True(journal.Claim(Utc, 30));
    }

    [Fact]
    public void Unreadable_queue_root_does_not_look_like_an_empty_healthy_queue()
    {
        using var folder = new Folder();
        string root = Path.Combine(folder.Path, "photos");
        File.WriteAllText(root, "not a queue directory");
        var journal = new StudyPhotoJournal(root, FakeProtection);
        Assert.Null(journal.Next("scope", "camera", "mic", Utc));
        Assert.False(journal.Claim(Utc, 30));
        Assert.Equal("PHOTO_QUEUE_UNAVAILABLE", journal.Error);
        Assert.Equal("not a queue directory", File.ReadAllText(root));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Healthy_queue_reread_recovers_temporary_read_failure_without_resetting_cooldown(bool acknowledged)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        Assert.True(journal.Claim(Utc, 30));
        var packet = Packet(); journal.Save(packet);
        string file = Assert.Single(Directory.GetFiles(folder.Path, "*.photo"));
        byte[] original = File.ReadAllBytes(file);
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(journal.Next("scope", "camera", "mic", Utc));
            Assert.Null(journal.Error);
            Assert.Equal((0, 1), journal.QueueCounts());
            Assert.False(journal.Claim(Utc, 30));
        }
        Assert.Equal(original, File.ReadAllBytes(file));
        if (acknowledged) journal.Remove(Guid.Parse(packet.Metadata["eventId"]!.GetValue<string>()));
        var restored = journal.Next("scope", "camera", "mic", Utc);
        Assert.Equal(!acknowledged, restored is not null);
        Assert.Null(journal.Error);
        clock.Ms = 29999; Assert.False(journal.Claim(Utc.AddHours(1), 30));
        clock.Ms = 30000; Assert.True(journal.Claim(Utc.AddSeconds(30), 30));
        if (!acknowledged) Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Queue_recovery_cannot_erase_an_independent_cooldown_read_failure(bool overlap)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); var clock = new Clock();
        var journal = new StudyPhotoJournal(folder.Path, FakeProtection, clock);
        string cooldown = Path.Combine(folder.Path, "cooldown.json");
        const string broken = "invalid cooldown"; File.WriteAllText(cooldown, broken);
        Assert.False(journal.Claim(Utc, 30));
        journal.Save(Packet()); string file = Assert.Single(Directory.GetFiles(folder.Path, "*.photo"));
        if (overlap)
        {
            using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Null(journal.Next("scope", "camera", "mic", Utc));
        }
        Assert.NotNull(journal.Next("scope", "camera", "mic", Utc));
        Assert.Equal("PHOTO_JOURNAL_DAMAGED", journal.Error);
        clock.Ms = 60000; Assert.False(journal.Claim(Utc.AddMinutes(1), 30));
        Assert.Equal(broken, File.ReadAllText(cooldown));
    }

    [Fact]
    public async Task Formal_pending_photo_reread_clears_only_the_recovered_queue_fault()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new Folder(); int captures = 0;
        var journal = new StudyPhotoJournal(Path.Combine(folder.Path, "photos"), FakeProtection);
        journal.Save(Packet()); string file = Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "photos"), "*.photo"));
        await using var noise = new NoiseService(_ => { captures++; throw new InvalidOperationException("No real microphone"); }, () => []);
        var n = noise.Snapshot();
        Assert.Equal("Succeeded", noise.Handle(new(1, Guid.NewGuid(), "noise.command", Noise: new("select", n.InstanceId, n.Revision, "mic"))).Outcome);
        var devices = new StudyDeviceService(() => [new("camera", "Synthetic camera")], Path.Combine(folder.Path, "devices"));
        var d = devices.Snapshot();
        Assert.Equal("Succeeded", devices.Handle(new(1, Guid.NewGuid(), "study.devices.select",
            StudyCamera: new("select", d.InstanceId, d.Revision, "camera"))).Outcome);
        await using var photos = new StudyPhotoService(() => ("scope", false, new(null, "UNAVAILABLE", "", "", "Outside", "", false, null, null, null, null)),
            noise, devices, (_, _) => { captures++; throw new InvalidOperationException("No real camera"); }, journal, background: false);
        photos.BindPhotos("scope");
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(photos.PendingPhoto()); Assert.Equal("PHOTO_QUEUE_REVIEW", photos.Snapshot().Reason);
        }
        Assert.NotNull(photos.PendingPhoto());
        Assert.Equal("NotRequired", photos.Snapshot().State); Assert.Null(photos.Snapshot().Reason);
        Assert.Equal(0, captures); Assert.Equal("Idle", noise.Snapshot().State);
    }
}
