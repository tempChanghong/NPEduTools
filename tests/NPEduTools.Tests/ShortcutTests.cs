using NPEduTools.App;

namespace NPEduTools.Tests;

public sealed class ShortcutTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NPEduTools.Tests", Guid.NewGuid().ToString("N"));
    private static ShortcutEntry Link(string name = "教学平台", string target = "https://example.com/course") => new(Guid.NewGuid(), name, "url", target);

    [Fact]
    public void CompactDescriptionKeepsTheFilenameSuffixAndFullTooltip()
    {
        var entry = new ShortcutEntry(Guid.NewGuid(), "课件", "file", @"C:\课件\第十二单元复习与📚拓展教学资料课堂讲评及课后练习-02.pptx");
        Assert.StartsWith("第十二单元复习与…", entry.CompactTarget);
        Assert.EndsWith("-02.pptx · 课件", entry.CompactTarget);
        Assert.Contains(entry.Target, entry.Tip);
    }

    [Theory]
    [InlineData("PPTX", "PPT")]
    [InlineData("pdf", "PDF")]
    [InlineData("xlsx", "XLS")]
    [InlineData("docx", "DOC")]
    [InlineData("mp4", "video")]
    [InlineData("mp3", "audio")]
    [InlineData("dat", "file")]
    public void FileLabelsKeepTheOriginalAndAvoidRepeatingTheTitle(string extension, string icon)
    {
        string file = $"复习课.{extension}";
        var entry = new ShortcutEntry(Guid.NewGuid(), file, "file", Path.Combine(_directory, file));
        Assert.Equal(icon, entry.IconKind);
        Assert.Equal("复习课", entry.DisplayName);
        Assert.StartsWith(extension.ToUpperInvariant() + " · ", entry.Caption);
        Assert.DoesNotContain("复习课", entry.Caption);
        Assert.Equal(file, entry.Name);
        Assert.Contains(file, (entry with { Name = "课后练习" }).Caption);
    }

    [Fact]
    public void RoundTripPreservesIdsNamesAndOrderIncludingMissingFiles()
    {
        var catalog = new ShortcutCatalog(Path.Combine(_directory, "items.json"));
        Assert.Empty(catalog.Read());
        var file = new ShortcutEntry(Guid.NewGuid(), "课件", "file", Path.Combine(_directory, "lesson.pptx"));
        var link = Link();
        catalog.Save([file, link]);
        Assert.Equal([file, link], catalog.Read());
        catalog.Save([link with { Name = "教学资源" }, file]);
        var reloaded = new ShortcutCatalog(Path.Combine(_directory, "items.json")).Read();
        Assert.Equal(link.Id, reloaded[0].Id);
        Assert.Equal("教学资源", reloaded[0].Name);
        Assert.Equal(file, reloaded[1]);
    }

    [Fact]
    public void BrokenOrNewerConfigurationIsPreserved()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "items.json");
        var catalog = new ShortcutCatalog(path);
        File.WriteAllText(path, "{broken");
        Assert.Throws<System.Text.Json.JsonException>(() => catalog.Read());
        Assert.Equal("{broken", File.ReadAllText(path));
        File.WriteAllText(path, "{\"Version\":9,\"Items\":[]}");
        Assert.Throws<InvalidDataException>(() => catalog.Read());
        Assert.Contains("9", File.ReadAllText(path));
    }

    [Fact]
    public void InvalidMutationDoesNotReplaceSavedCatalog()
    {
        var catalog = new ShortcutCatalog(Path.Combine(_directory, "items.json"));
        var entry = Link();
        catalog.Save([entry]);
        Assert.Throws<InvalidDataException>(() => catalog.Save([entry, entry]));
        Assert.Throws<InvalidDataException>(() => catalog.Save(Enumerable.Range(0, 25).Select(_ => Link()).ToArray()));
        Assert.Equal([entry], catalog.Read());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedValidCatalogCannotReplaceReadableConfiguration(bool existing)
    {
        string path = Path.Combine(_directory, "items.json");
        var catalog = new ShortcutCatalog(path);
        var saved = Link();
        if (existing) catalog.Save([saved]);
        byte[]? original = existing ? File.ReadAllBytes(path) : null;
        string target = @"C:\课堂资料\" + string.Join("\\", Enumerable.Repeat(new string('课', 120), 10)) + @"\课件.pptx";
        var entries = Enumerable.Range(0, ShortcutCatalog.MaximumItems)
            .Select(index => new ShortcutEntry(Guid.NewGuid(), $"课件 {index}", "file", target)).ToArray();
        foreach (var entry in entries) Assert.Equal(entry, ShortcutCatalog.Normalize(entry));
        Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ShortcutDocument(1, entries)).Length > 128 * 1024);

        Assert.Throws<InvalidDataException>(() => catalog.Save(entries));

        Assert.Equal(existing ? new[] { saved } : [], catalog.Read());
        if (existing) Assert.Equal(original, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
        if (Directory.Exists(_directory)) Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void ValidChinesePathsAtMaximumItemCountRemainReadableAfterSaving()
    {
        var catalog = new ShortcutCatalog(Path.Combine(_directory, "items.json"));
        string target = @"C:\课堂资料\" + string.Join("\\", Enumerable.Repeat(new string('课', 120), 4)) + @"\课件.pptx";
        var entries = Enumerable.Range(0, ShortcutCatalog.MaximumItems)
            .Select(index => new ShortcutEntry(Guid.NewGuid(), $"课件 {index}", "file", target)).ToArray();
        catalog.Save(entries);
        Assert.Equal(entries, catalog.Read());
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("ms-settings:startupapps")]
    [InlineData("https://")]
    [InlineData("example.com")]
    public void WebsiteItemsAcceptOnlyExplicitHttpUrls(string target) =>
        Assert.Throws<InvalidDataException>(() => ShortcutCatalog.Normalize(Link(target: target)));

    [Fact]
    public void DraftValidationReportsOnlyTheFirstIssueAndSharesSaveRules()
    {
        var draft = new ShortcutEntry(Guid.NewGuid(), "  ", "app", @" C:\课堂资料\课件.pptx ");
        Assert.Null(ShortcutCatalog.NormalizeDraft(draft, out var nameError, out var targetError));
        Assert.NotNull(nameError);
        Assert.Null(targetError);
        draft = draft with { Name = "  本周课件 " };
        Assert.Null(ShortcutCatalog.NormalizeDraft(draft, out nameError, out targetError));
        Assert.Null(nameError);
        Assert.NotNull(targetError);
        Assert.Equal(ShortcutCatalog.TargetError(draft.Kind, draft.Target), targetError);
        Assert.Equal(targetError, Assert.Throws<InvalidDataException>(() => ShortcutCatalog.Normalize(draft)).Message);
        Assert.Null(ShortcutCatalog.TargetError("file", draft.Target));
        Assert.Equal(draft with { Kind = "file", Name = "本周课件", Target = draft.Target.Trim() },
            ShortcutCatalog.Normalize(draft with { Kind = "file" }));
        Assert.Throws<InvalidDataException>(() => ShortcutCatalog.Normalize(draft with { Kind = "file", Id = Guid.Empty }));
    }

    [Fact]
    public void UrlLaunchDoesNotInterpretShellMetacharactersAsArguments()
    {
        const string target = "https://example.com/?q=lesson&next=%22test%22";
        var start = ShortcutCatalog.PrepareLaunch(Link(target: target));
        Assert.Equal(target, start.FileName);
        Assert.True(start.UseShellExecute);
        Assert.Equal("", start.Arguments);
        Assert.Empty(start.ArgumentList);
    }

    [Fact]
    public void FilesUseTheirExactPathAndMissingFilesFailBeforeShellDispatch()
    {
        Directory.CreateDirectory(_directory);
        string file = Path.Combine(_directory, "lesson & notes.txt");
        var entry = new ShortcutEntry(Guid.NewGuid(), "课堂笔记", "file", file);
        Assert.Throws<FileNotFoundException>(() => ShortcutCatalog.PrepareLaunch(entry));
        File.WriteAllText(file, "lesson");
        var start = ShortcutCatalog.PrepareLaunch(entry);
        Assert.Equal(file, start.FileName);
        Assert.Equal(_directory, start.WorkingDirectory);
        Assert.Equal("", start.Arguments);
        Assert.Equal("open", start.Verb);
    }

    [Theory]
    [InlineData("app", "relative.exe")]
    [InlineData("app", "C:\\test.cmd")]
    [InlineData("unknown", "https://example.com")]
    [InlineData("file", "C:\\file.txt\" & echo hi")]
    public void InvalidKindsOrPathsCannotBeLaunched(string kind, string target) =>
        Assert.Throws<InvalidDataException>(() => ShortcutCatalog.Normalize(new(Guid.NewGuid(), "test", kind, target)));

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
