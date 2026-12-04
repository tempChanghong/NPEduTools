using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Tests;

public sealed class RecordingSessionEvidenceTests
{
    [Fact]
    public void VerifiesTheExactSavedSessionAndCanReadItRepeatedly()
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(fixture.Output, [1, 2, 3]);
        fixture.WriteManifest(fixture.State("Saved", 3));

        var manifest = File.ReadAllBytes(fixture.Manifest);
        var finding = RecordingSessionEvidence.Inspect(fixture.Entry);

        Assert.Equal(Path.Combine(fixture.Root, ".npeedutools-sessions", $"自动微课-{fixture.Entry.SessionId:N}"),
            RecordingSessionEvidence.GetAutomaticDirectory(fixture.Root, fixture.Entry.SessionId));
        Assert.Equal(new RecordingSessionFinding(fixture.Output, false, 3), finding);
        Assert.Equal(finding, RecordingSessionEvidence.Inspect(fixture.Entry));
        Assert.Equal(manifest, File.ReadAllBytes(fixture.Manifest));
    }

    [Theory]
    [InlineData("Recording")]
    [InlineData("Saving")]
    [InlineData("Failed")]
    public void OutputFileWithoutSavedEvidenceDoesNotProveCompletion(string phase)
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(fixture.Output, [1, 2, 3]);
        fixture.WriteManifest(fixture.State(phase, 3) with { OutputFile = fixture.Output });

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("session")]
    [InlineData("occurrence")]
    [InlineData("output")]
    public void RejectsAValidLookingManifestForADifferentSession(string mismatch)
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(fixture.Output, [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(fixture.Directory, "part-0001.mkv"), [4]);
        var state = fixture.State("Saved", 3);
        var control = state.Control!;
        state = state with
        {
            Control = mismatch switch
            {
                "owner" => control with { Owner = "Manual" },
                "session" => control with { SessionId = Guid.NewGuid() },
                "occurrence" => control with { OccurrenceId = "another-lesson" },
                _ => control
            }
        };
        fixture.WriteManifest(state, ["part-0001.mkv"], output: mismatch == "output" ? fixture.Output + ".other" : null);

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(300, 3, false)]
    [InlineData(3, 3, true)]
    public void SavedRequiresMatchingNonzeroLengthAndTheExactOutputPath(int reportedBytes, int actualBytes, bool wrongPath)
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(fixture.Output, new byte[actualBytes]);
        var state = fixture.State("Saved", reportedBytes);
        fixture.WriteManifest(wrongPath ? state with { OutputFile = fixture.Output + ".other" } : state);

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Fact]
    public void RejectsEmptyRelativeWrongLayerAndNoncanonicalPaths()
    {
        using var fixture = new SessionFixture();
        fixture.WriteManifest(fixture.State("Saved", 3));
        File.WriteAllBytes(fixture.Output, [1, 2, 3]);
        var name = Path.GetFileName(fixture.Directory);
        var wrongParent = Path.Combine(fixture.Root, "other-sessions", name);
        System.IO.Directory.CreateDirectory(wrongParent);
        File.Copy(fixture.Manifest, Path.Combine(wrongParent, "session.json"));

        foreach (string? path in new[] { null, "", name, wrongParent, Path.Combine(fixture.Directory, "..", name) })
            Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry with { RecoveryDirectory = path }));
    }

    [Fact]
    public void IgnoresUnlistedPartsAndFindsAListedNonemptyPartAfterAnIncompleteRecording()
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "part-0002.mkv"), []);
        File.WriteAllBytes(Path.Combine(fixture.Directory, "part-0003.mkv"), [7]);
        var state = fixture.State("Failed", 1);
        fixture.WriteManifest(state, ["part-0001.mkv", "part-0002.mkv"]);

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));

        fixture.WriteManifest(state, ["part-0001.mkv", "part-0002.mkv", "part-0003.mkv"]);
        Assert.Equal(new RecordingSessionFinding(null, true), RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Fact]
    public void RejectsTraversalInPartNames()
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "..", "part-0001.mkv"), [7]);
        fixture.WriteManifest(fixture.State("Failed", 1), ["../part-0001.mkv"]);

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Fact]
    public void RejectsDuplicatePartNames()
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "part-0001.mkv"), [7]);
        fixture.WriteManifest(fixture.State("Failed", 1), ["part-0001.mkv", "part-0001.mkv"]);

        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    [Fact]
    public void RejectsMalformedUnknownAndOversizedManifests()
    {
        using var fixture = new SessionFixture();
        File.WriteAllBytes(fixture.Output, [1, 2, 3]);
        fixture.WriteManifest(fixture.State("Saved", 3), version: 2);
        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));

        File.WriteAllText(fixture.Manifest, "{invalid");
        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));

        fixture.WriteManifest(fixture.State("Saved", 3) with { Message = new string(' ', 1024 * 1024) });
        Assert.Equal(default, RecordingSessionEvidence.Inspect(fixture.Entry));
    }

    private sealed class SessionFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"recording-evidence-{Guid.NewGuid():N}");
        public string Directory { get; }
        public string Manifest => Path.Combine(Directory, "session.json");
        public string Output => Path.Combine(Root, $"自动微课-{Entry.SessionId:N}.mp4");
        public RecordingExecution Entry { get; }

        public SessionFixture()
        {
            var session = Guid.NewGuid();
            Directory = RecordingSessionEvidence.GetAutomaticDirectory(Root, session);
            System.IO.Directory.CreateDirectory(Directory);
            var start = new DateTimeOffset(2031, 4, 7, 19, 15, 0, TimeSpan.Zero);
            Entry = new("fixture-lesson", Guid.NewGuid(), DateOnly.FromDateTime(start.Date), false, start, start.AddMinutes(45),
                "数学", session, "Interrupted", "", RecoveryDirectory: Directory);
        }

        public RecordingState State(string phase, long bytes) =>
            new(phase, "fixture", Bytes: bytes, OutputFile: phase == "Saved" ? Output : null, RecoveryDirectory: Directory,
                Control: new("Automatic", Entry.SessionId, Entry.Key, 0, 0));

        public void WriteManifest(RecordingState state, string[]? parts = null, string? output = null, int version = 1) =>
            File.WriteAllText(Manifest, JsonSerializer.Serialize(new { version, output = output ?? Output, parts = parts ?? [], state }, RecordingContract.Json));

        public void Dispose() => System.IO.Directory.Delete(Root, recursive: true);
    }
}
