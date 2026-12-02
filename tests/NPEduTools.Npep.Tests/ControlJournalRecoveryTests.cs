using System.Text.Json.Nodes;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Npep.Tests;

public sealed class ControlJournalRecoveryTests
{
    private const string OutboxName = "runtime-control-outbox.json";

    [Fact]
    public void InterruptedLegacyWriteDoesNotReplaceTheCommittedRecord()
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        string outbox = Path.Combine(directory.Path, OutboxName);
        var (id, original) = Entry();
        new NpepControlJournal(directory.Path).Save(id, original);

        var unfinished = original.Copy();
        unfinished["ack"] = true;
        string abandoned = outbox + ".pending";
        string staged = new JsonObject { [id] = unfinished.Copy() }.ToJsonString();
        File.WriteAllText(abandoned, staged);

        var reopened = new NpepControlJournal(directory.Path);
        Assert.True(JsonNode.DeepEquals(original, reopened.Entries[id]));
        reopened.Save(id, unfinished);

        var durable = new NpepControlJournal(directory.Path);
        Assert.Equal(id, Assert.Single(durable.Entries).Key);
        Assert.True(JsonNode.DeepEquals(unfinished, durable.Entries[id]));
        Assert.Equal(staged, File.ReadAllText(abandoned));
    }

    [Fact]
    public void InterruptedFirstLegacyWriteDoesNotCreateAnOperation()
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        var (id, entry) = Entry();
        string outbox = Path.Combine(directory.Path, OutboxName);
        File.WriteAllText(outbox + ".pending", new JsonObject { [id] = entry }.ToJsonString());

        Assert.Empty(new NpepControlJournal(directory.Path).Entries);
        Assert.False(File.Exists(outbox));
    }

    [Fact]
    public void ReplacementFailureCanRetryTheSameOperationAfterUnlock()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows file sharing prevents replacement.
        using var directory = new TestDirectory();
        Directory.CreateDirectory(directory.Path);
        string outbox = Path.Combine(directory.Path, OutboxName);
        var journal = new NpepControlJournal(directory.Path);
        var (id, original) = Entry();
        journal.Save(id, original);
        byte[] committed = File.ReadAllBytes(outbox);
        var updated = original.Copy();
        updated["ack"] = true;

        using (File.Open(outbox, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(() => journal.Save(id, updated));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Equal(committed, File.ReadAllBytes(outbox));
            Assert.True(JsonNode.DeepEquals(original, journal.Entries[id]));
        }

        journal.Save(id, updated);
        var reopened = new NpepControlJournal(directory.Path);
        Assert.Equal(id, Assert.Single(reopened.Entries).Key);
        Assert.True(JsonNode.DeepEquals(updated, reopened.Entries[id]));
        Assert.Equal(outbox, Assert.Single(Directory.EnumerateFiles(directory.Path)));
    }

    private static (string Id, JsonObject Value) Entry()
    {
        var examples = (JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "n3-examples.json")))!["cases"]!;
        var operation = (JsonObject)examples.OfType<JsonObject>().First(example =>
            example.Text("definition") == "operation" && example["valid"]!.GetValue<bool>())["value"]!.DeepClone();
        return (operation.Text("operationId"), new JsonObject { ["scope"] = "test-scope", ["operation"] = operation });
    }
}
