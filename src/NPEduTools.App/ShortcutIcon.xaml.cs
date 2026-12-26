using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace NPEduTools.App;

public partial class ShortcutIcon : UserControl
{
    // The same catalog entry can appear on three surfaces. Drop its cache when the entry is replaced.
    private static readonly ConditionalWeakTable<ShortcutEntry, Task<BitmapSource?>> Icons = new();
    internal static readonly DependencyProperty TypeTileOnlyProperty = DependencyProperty.RegisterAttached(
        "TypeTileOnly", typeof(bool), typeof(ShortcutIcon), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public ShortcutIcon()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshIcon();
        DataContextChanged += (_, _) => RefreshIcon();
    }

    private async void RefreshIcon()
    {
        NativeIcon.Source = null;
        TypeTile.Visibility = Visibility.Visible;
        if (!IsLoaded || (bool)GetValue(TypeTileOnlyProperty) || DataContext is not ShortcutEntry { Kind: "app" } entry ||
            !entry.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;

        var icon = await Icons.GetValue(entry, item => Task.Run(() => ReadIcon(item.Target)));
        if (icon is null || !ReferenceEquals(DataContext, entry)) return;
        NativeIcon.Source = icon;
        TypeTile.Visibility = Visibility.Collapsed;
    }

    private static BitmapSource? ReadIcon(string path)
    {
        try
        {
            // Never follow a Shell shortcut, network path, or a redirected/cloud directory for a preview.
            if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                path.AsSpan(2).Contains(':') || new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return null;
            path = Path.GetFullPath(path);
            var parts = new Stack<string>();
            for (string? part = path; part is not null; part = Path.GetDirectoryName(part)) parts.Push(part);
            foreach (string part in parts)
                if ((File.GetAttributes(part) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) return null;

            using var icon = System.Drawing.Icon.ExtractIcon(path, 0, 96);
            if (icon is null) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }
}
