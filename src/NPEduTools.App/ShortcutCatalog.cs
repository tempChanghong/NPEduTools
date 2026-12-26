using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NPEduTools.App;

public sealed record ShortcutEntry(Guid Id, string Name, string Kind, string Target)
{
    [JsonIgnore] public string KindLabel => Kind switch { "app" => "应用", "file" => "文件", _ => "网址" };
    [JsonIgnore] public string IconKind => Kind != "file" ? Kind : Path.GetExtension(Target).ToLowerInvariant() switch
    {
        ".ppt" or ".pptx" or ".pptm" or ".pps" or ".ppsx" => "PPT",
        ".pdf" => "PDF",
        ".xls" or ".xlsx" or ".xlsm" => "XLS",
        ".doc" or ".docx" or ".docm" => "DOC",
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".webm" or ".m4v" => "video",
        ".mp3" or ".m4a" or ".wav" or ".aac" or ".ogg" or ".wma" or ".flac" => "audio",
        _ => "file"
    };
    [JsonIgnore] public string Glyph => IconKind switch
    {
        "app" => "\uECAA", "url" => "\uE774", "video" => "\uE714", "audio" => "\uE8D6",
        "PPT" or "PDF" or "XLS" or "DOC" => IconKind,
        _ => "\uE8A5"
    };

    // Keep custom names intact. Only move an automatically repeated extension to the caption.
    [JsonIgnore] public string DisplayName => Kind != "url" &&
        Name.Equals(Path.GetFileName(Target), StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileNameWithoutExtension(Name) is { Length: > 0 } stem ? stem : Name;

    [JsonIgnore] public string Caption
    {
        get
        {
            if (Kind == "url") return CompactTarget;
            if (!DisplayName.Equals(Path.GetFileNameWithoutExtension(Target), StringComparison.OrdinalIgnoreCase))
                return CompactTarget;
            string extension = Path.GetExtension(Target).TrimStart('.');
            string type = Kind == "app" || extension.Length is 0 or > 8 ? KindLabel : extension.ToUpperInvariant();
            string? folder = Path.GetFileName(Path.GetDirectoryName(Target));
            return string.IsNullOrEmpty(folder) ? type : $"{type} · {folder}";
        }
    }
    [JsonIgnore] public string OpenId => "ShortcutOpen_" + Id.ToString("N");
    [JsonIgnore] public string Tip => Name + "\n" + Target;
    [JsonIgnore] public string CompactTarget
    {
        get
        {
            if (Kind == "url" && Uri.TryCreate(Target, UriKind.Absolute, out var url))
                return url.Authority + (url.AbsolutePath == "/" ? "" : url.AbsolutePath);

            string name = Path.GetFileName(Target);
            // Preserve distinguishing suffixes such as lesson numbers and extensions in narrow rows.
            if (name.Length > 22)
            {
                var parts = StringInfo.ParseCombiningCharacters(name);
                if (parts.Length > 22) name = name[..parts[8]] + "…" + name[parts[^11]..];
            }
            string? folder = Path.GetFileName(Path.GetDirectoryName(Target));
            return string.IsNullOrEmpty(folder) ? name : $"{name} · {folder}";
        }
    }
}

public sealed record ShortcutDocument(int Version, ShortcutEntry[] Items);

public sealed class ShortcutCatalog(string path)
{
    public const int MaximumItems = 24;
    private const int MaximumDocumentBytes = 128 * 1024;
    public static string PathFor(string endpoint) => StartupPreferencesStore.PathFor(endpoint).Replace(".startup.json", ".shortcuts.json", StringComparison.Ordinal);

    public ShortcutEntry[] Read()
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > MaximumDocumentBytes) throw new InvalidDataException("快捷启动配置过大。");
        var document = JsonSerializer.Deserialize<ShortcutDocument>(File.ReadAllText(path));
        if (document is null || document.Version != 1 || document.Items is null)
            throw new InvalidDataException("无法识别快捷启动配置版本。");
        ValidateList(document.Items);
        return document.Items;
    }

    public void Save(ShortcutEntry[] items)
    {
        ValidateList(items);
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(new ShortcutDocument(1, items));
        if (content.Length > MaximumDocumentBytes)
            throw new InvalidDataException("快捷启动配置过大，请减少项目或缩短路径、网址。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void ValidateList(ShortcutEntry[] items)
    {
        if (items.Length > MaximumItems || items.Any(item => item is null) || items.Select(item => item.Id).Distinct().Count() != items.Length)
            throw new InvalidDataException("快捷启动配置包含重复项目或项目过多。");
        foreach (var item in items) Normalize(item);
    }

    public static ShortcutEntry Normalize(ShortcutEntry entry) =>
        NormalizeDraft(entry, out var nameError, out var targetError) ?? throw new InvalidDataException(nameError ?? targetError);

    internal static ShortcutEntry? NormalizeDraft(ShortcutEntry entry, out string? nameError, out string? targetError)
    {
        if (entry.Id == Guid.Empty) throw new InvalidDataException("快捷项缺少标识。");
        if (entry.Kind is not ("app" or "file" or "url")) throw new InvalidDataException("请选择应用、文件或网址。");
        nameError = NameError(entry.Name);
        targetError = null;
        if (nameError is not null) return null;
        targetError = CheckTarget(entry.Kind, entry.Target, true, out string target);
        if (targetError is not null) return null;
        return entry with { Name = entry.Name.Trim(), Target = target };
    }

    internal static string? NameError(string? value)
    {
        string name = value?.Trim() ?? "";
        return name.Length is < 1 or > 40 || name.Any(char.IsControl) ? "请填写 1–40 个字符的名称。" : null;
    }

    internal static string? TargetError(string kind, string value) => CheckTarget(kind, value, false, out _);

    private static string? CheckTarget(string kind, string? value, bool normalize, out string target)
    {
        target = value?.Trim() ?? "";
        if (target.Length is < 1 or > 2048 || target.Any(char.IsControl)) return "请填写有效的路径或网址。";
        if (kind == "url")
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host))
                return "请输入以 https:// 或 http:// 开头的完整网址。";
            if (normalize) target = uri.AbsoluteUri;
        }
        else
        {
            if (!Path.IsPathFullyQualified(target) || target.IndexOfAny(['"', '<', '>', '|', '*', '?']) >= 0)
                return "请选择文件，或填写完整的文件路径。";
            // Full path expansion can access the file system on Windows. Only do it at commit/load time.
            if (normalize) target = Path.GetFullPath(target);
            if (kind == "app" && Path.GetExtension(target).ToLowerInvariant() is not (".exe" or ".lnk"))
                return "请选择 .exe 或 .lnk 文件，或将类型改为“文件”。";
        }
        return null;
    }

    public static ProcessStartInfo PrepareLaunch(ShortcutEntry entry)
    {
        entry = Normalize(entry);
        if (entry.Kind != "url" && !File.Exists(entry.Target))
            throw new FileNotFoundException("文件不存在或无法访问，请点击“编辑”重新选择位置。", entry.Target);
        return new ProcessStartInfo(entry.Target)
        {
            UseShellExecute = true,
            WorkingDirectory = entry.Kind == "url" ? "" : Path.GetDirectoryName(entry.Target)!,
            Verb = "open"
        };
    }
}
