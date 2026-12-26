using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

internal sealed record HomeworkChoice(string Id, string Subject, string Summary, string Sources,
    string FullSubject, string FullTitle, string FullSources, string? Detail = null)
{
    public string AccessibleName => Detail is null
        ? $"{FullSubject}，{FullTitle}，{FullSources}"
        : $"{FullSubject}，{FullTitle}，{Detail}，{FullSources}";

    public override string ToString() => AccessibleName;

    public static HomeworkChoice[] Build(IReadOnlyList<StudyHomeworkItem> items, FontFamily family, FontFamily heading)
    {
        var body = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var bold = new Typeface(heading, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var work = items.Where(StudyHomeworkPages.IsDisplayable).ToArray();
        var rows = new HomeworkChoice[work.Length];
        var labels = new Dictionary<(string Text, int Size, int Width), string>();

        // The picker scales with the 1920-wide canvas. Reserve the scrollbar even before rows are realized.
        string Label(string text, int size, int width)
        {
            var key = (text, size, width);
            if (!labels.TryGetValue(key, out var label))
                labels[key] = label = Fit(text, size == 26 ? bold : body, size, width);
            return label;
        }

        for (int i = 0; i < work.Length; i++)
        {
            var item = work[i];
            string sources = string.Join(" · ", item.Sources.Select(source => source.Name));
            var title = (string.IsNullOrWhiteSpace(item.Title) ? item.Content : item.Title).AsSpan().TrimStart();
            int end = title.IndexOfAny('\r', '\n');
            if (end >= 0) title = title[..end];
            string summary = Label(title.TrimEnd().ToString(), 23, 460);
            rows[i] = new(item.Id, Label(item.Subject, 26, 194), summary, Label(sources, 21, 240),
                item.Subject, string.IsNullOrWhiteSpace(item.Title) ? summary : SingleLine(item.Title), sources);
        }

        // Group by what the teacher can see, including ellipses. Preserve snapshot order and selection IDs.
        foreach (var group in Enumerable.Range(0, rows.Length).GroupBy(i => (rows[i].Subject, rows[i].Summary, rows[i].Sources)))
        {
            if (group.Count() < 2) continue;
            int[] indices = group.ToArray();
            var excerpts = DistinguishingText(indices, rows, work);
            var prefixes = SharedPrefixes(excerpts);
            for (int j = 0; j < indices.Length; j++)
            {
                int i = indices[j];
                string detail = excerpts.Length == 0 ? $"第 {j + 1} 份" : string.IsNullOrWhiteSpace(excerpts[j])
                    ? "仅标题" : Label(NearDifference(excerpts[j], prefixes[j]), 22, 700);
                rows[i] = rows[i] with { Detail = detail };
            }
            foreach (var duplicates in indices.GroupBy(i => rows[i].Detail))
            {
                if (duplicates.Count() < 2) continue;
                int number = 0;
                foreach (int i in duplicates)
                    rows[i] = rows[i] with { Detail = Label($"第 {++number} 份  {rows[i].Detail}".TrimEnd(), 22, 700) };
            }
        }
        return rows;
    }

    private static string SingleLine(string text) => Regex.Replace(text.Trim(), @"\s+", " ");

    private static string[] DistinguishingText(int[] indices, HomeworkChoice[] rows, StudyHomeworkItem[] work)
    {
        Func<int, string>[] fields =
        [
            i => rows[i].FullTitle,
            i => SingleLine(work[i].Content),
            i => rows[i].FullSources,
            i => rows[i].FullSubject
        ];
        foreach (var field in fields)
        {
            var values = indices.Select(field).ToArray();
            if (values.Any(value => value != values[0])) return values;
        }
        return [];
    }

    private static int[] SharedPrefixes(string[] texts)
    {
        // Compare sorted neighbors so a third, unrelated excerpt cannot hide a long prefix shared by two rows.
        var order = Enumerable.Range(0, texts.Length).OrderBy(i => texts[i], StringComparer.Ordinal).ToArray();
        var prefixes = new int[texts.Length];
        for (int i = 1; i < order.Length; i++)
        {
            int a = order[i - 1], b = order[i];
            int shared = texts[a].AsSpan().CommonPrefixLength(texts[b].AsSpan());
            prefixes[a] = Math.Max(prefixes[a], shared);
            prefixes[b] = shared;
        }
        return prefixes;
    }

    private static string NearDifference(string text, int prefix)
    {
        int start = 0;
        if (prefix > 16)
        {
            // Keep a few characters of context without starting inside an emoji or combining sequence.
            while (start < prefix - 6)
            {
                int next = start + StringInfo.GetNextTextElementLength(text.AsSpan(start));
                if (next > prefix - 6) break;
                start = next;
            }
        }
        return start == 0 ? text : "…" + text[start..];
    }

    private static string Fit(string text, Typeface face, int size, int width)
    {
        if (text.Length == 0) return text;
        bool Fits(string value) => new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            face, size, Brushes.White, 1).Width <= width;

        // Bound text shaping for very long bodies, but let narrow titles use the available width.
        Span<int> ends = stackalloc int[193];
        ends[0] = 0;
        int count = 0, length = 0;
        while (count < ends.Length - 1 && length < text.Length)
        {
            length += StringInfo.GetNextTextElementLength(text.AsSpan(length));
            ends[++count] = length;
        }
        if (length == text.Length && Fits(text)) return text;
        int low = 0, high = count;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (Fits(text[..ends[mid]] + "…")) low = mid;
            else high = mid - 1;
        }
        return text[..ends[low]] + "…";
    }
}
