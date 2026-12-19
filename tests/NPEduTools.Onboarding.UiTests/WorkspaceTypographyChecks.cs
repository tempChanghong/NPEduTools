using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static IEnumerable<GlyphRun> TypographyRuns(Drawing drawing)
    {
        if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
        if (drawing is DrawingGroup group)
            foreach (Drawing child in group.Children)
                foreach (var run in TypographyRuns(child)) yield return run;
    }

    private static TextBlock TypographySample(FontFamily font, FontWeight weight, string text, double size)
    {
        var block = new TextBlock { FontFamily = font, FontWeight = weight, FontSize = size, Text = text };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        block.Arrange(new Rect(block.DesiredSize));
        block.UpdateLayout();
        return block;
    }

    private static void CheckWorkspaceTypography()
    {
        var app = Application.Current;
        var body = (FontFamily)app.FindResource("TeacherFont");
        var heading = (FontFamily)app.FindResource("TeacherHeadingFont");
        var display = (FontFamily)app.FindResource("DisplayDigits");
        foreach (var (weight, name) in new[] { (FontWeights.Normal, "Regular"), (FontWeights.Medium, "Medium"),
            (FontWeights.SemiBold, "SemiBold"), (FontWeights.Bold, "Bold") })
        {
            var family = weight == FontWeights.SemiBold ? heading : body;
            var sample = TypographySample(family, weight, "Inter 07:38", 24);
            var glyphs = TypographyRuns(VisualTreeHelper.GetDrawing(sample)!).ToArray();
            Assert(glyphs.Length > 0 && glyphs.All(g => g.GlyphTypeface.FontUri.Scheme == "pack" &&
                g.GlyphTypeface.FontUri.AbsolutePath.EndsWith($"/Inter-{name}.ttf", StringComparison.OrdinalIgnoreCase) &&
                g.GlyphTypeface.StyleSimulations == StyleSimulations.None),
                $"Expected packaged Inter {name}, got {string.Join(", ", glyphs.Select(g => g.GlyphTypeface.FontUri))}");
            var widths = "0123456789".Select(c => TypographySample(family, weight, c.ToString(), 24).DesiredSize.Width).ToArray();
            Assert(widths.Max() - widths.Min() < .01, $"Inter {name} digits changed width");
        }

        foreach (var (family, weight, face) in new[] { (body, FontWeights.Normal, "MiSans Regular"),
            (body, FontWeights.Medium, "MiSans Regular"), (body, FontWeights.Bold, "MiSans Regular"),
            (heading, FontWeights.SemiBold, "MiSans Semibold") })
        {
            var text = TypographySample(family, weight, "课堂录制", 18);
            var glyphs = TypographyRuns(VisualTreeHelper.GetDrawing(text)!).ToArray();
            Assert(glyphs.Length > 0 && glyphs.All(g => g.GlyphIndices.All(id => id != 0) &&
                g.GlyphTypeface.FamilyNames.Values.Any(n => n.StartsWith("MiSans") || n.Contains("YaHei") || n.Contains("雅黑"))),
                "Chinese labels lost their CJK fallback");
            // Some MiSans versions map numeric weights to heavier faces. Compare the named face when installed.
            if (new Typeface(face).TryGetGlyphTypeface(out var expected) &&
                expected.FamilyNames.Values.Any(name => name.StartsWith("MiSans")))
                Assert(glyphs.All(g => g.GlyphTypeface.FontUri == expected.FontUri &&
                    g.GlyphTypeface.StyleSimulations == StyleSimulations.None), $"Expected {face} for {weight}");
        }
        var homework = TypographySample(HomeworkReadingText.ResolveFamily(body.Source), FontWeights.Normal, "WPF7", 22);
        Assert(TypographyRuns(VisualTreeHelper.GetDrawing(homework)!).Any(g =>
            g.GlyphTypeface.FontUri.AbsolutePath.EndsWith("/Inter-Regular.ttf", StringComparison.OrdinalIgnoreCase)),
            "homework pagination lost the packaged font");

        var timer = TypographySample(display, FontWeights.Bold, "07:17:47", 76);
        Assert(TypographyRuns(VisualTreeHelper.GetDrawing(timer)!).Any(g => g.GlyphTypeface.FamilyNames.Values.Contains("TCloudNumber")) &&
               Math.Abs(timer.DesiredSize.Width - TypographySample(display, FontWeights.Bold, "00:00:00", 76).DesiredSize.Width) < .01,
            "display clock changed font or numeral widths");
        Checks.Add("Actual WPF glyph runs use four packaged Inter weights, CJK fallback, and stable TCloudNumber display digits.");
    }
}
