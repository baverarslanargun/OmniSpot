using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SmartFileLauncher.UI.Services;

public static class PathHighlightTrimming
{
    private const string Ellipsis = "…";
    private static readonly SolidColorBrush MatchBrush = new(System.Windows.Media.Color.FromRgb(0x1D, 0x4E, 0xD8));

    static PathHighlightTrimming() => MatchBrush.Freeze();

    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "Path", typeof(string), typeof(PathHighlightTrimming), new PropertyMetadata(null, OnDisplayChanged));
    public static readonly DependencyProperty QueryProperty = DependencyProperty.RegisterAttached(
        "Query", typeof(string), typeof(PathHighlightTrimming), new PropertyMetadata(null, OnDisplayChanged));

    public static string? GetPath(DependencyObject element) => (string?)element.GetValue(PathProperty);
    public static void SetPath(DependencyObject element, string? value) => element.SetValue(PathProperty, value);
    public static string? GetQuery(DependencyObject element) => (string?)element.GetValue(QueryProperty);
    public static void SetQuery(DependencyObject element, string? value) => element.SetValue(QueryProperty, value);

    private static void OnDisplayChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBlock block) return;
        block.SizeChanged -= OnSizeChanged;
        if (GetQuery(block) is not null) block.SizeChanged += OnSizeChanged;
        Fit(block);
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) Fit((TextBlock)sender);
    }

    private static void Fit(TextBlock block)
    {
        var path = GetPath(block) ?? "";
        var (start, length) = FindMatch(path, GetQuery(block));
        if (length == 0)
        {
            block.Text = path;
            return;
        }

        var width = block.ActualWidth;
        var wrapping = block.TextWrapping != TextWrapping.NoWrap;
        var shown = new PathText(path, start, length);
        if (width > 0 && (!wrapping || double.IsFinite(block.MaxHeight)))
        {
            shown = Trim(shown, candidate =>
            {
                var formatted = FileNameTrimming.Format(block, candidate.Text, wrapping ? width : null);
                if (candidate.Length > 0)
                    formatted.SetFontWeight(FontWeights.Bold, candidate.Start, candidate.Length);
                return wrapping
                    ? formatted.Height <= block.MaxHeight + 0.5 && formatted.Width <= width + 0.5
                    : formatted.WidthIncludingTrailingWhitespace <= width + 0.5;
            });
        }

        block.Inlines.Clear();
        if (shown.Start > 0) block.Inlines.Add(new Run(shown.Text[..shown.Start]));
        if (shown.Length > 0)
        {
            var mark = new Run(shown.Text.Substring(shown.Start, shown.Length)) { FontWeight = FontWeights.Bold };
            if (!SystemParameters.HighContrast) mark.Foreground = MatchBrush;
            block.Inlines.Add(mark);
        }
        var end = shown.Start + shown.Length;
        if (end < shown.Text.Length) block.Inlines.Add(new Run(shown.Text[end..]));
    }

    internal static (int Start, int Length) FindMatch(string path, string? query)
    {
        if (query?.Contains('\\') != true) return default;
        var text = query.Trim();
        if (text is ['"', .., '"']) text = text[1..^1];
        if (text.Contains(@"\\", StringComparison.Ordinal))
        {
            var prefix = text.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\" : "";
            var parts = text.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            text = prefix + string.Join('\\', parts) + (parts.Length > 0 && text.EndsWith('\\') ? @"\" : "");
        }

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var rooted = System.IO.Path.IsPathFullyQualified(text);
        var start = rooted ? (path.StartsWith(text, comparison) ? 0 : -1) : path.LastIndexOf(text, comparison);
        if (start >= 0) return (start, text.Length);

        if (!text.EndsWith('\\') || text.Length < 2) return default;
        var leaf = text[..^1];
        if (rooted)
            return path.Equals(leaf, comparison) ? (0, leaf.Length) : default;
        return path.EndsWith(leaf, comparison) ? (path.Length - leaf.Length, leaf.Length) : default;
    }

    internal readonly record struct PathText(string Text, int Start, int Length);

    internal static PathText Trim(PathText path, Func<PathText, bool> fits)
    {
        if (fits(path)) return path;
        var matchEnd = path.Start + path.Length;
        var match = Crop(path.Start, matchEnd);
        if (!fits(match))
        {
            var visible = LargestFit(path.Length - 1, keep => fits(Crop(matchEnd - keep, matchEnd)));
            return visible > 0 ? Crop(matchEnd - visible, matchEnd) : new PathText(Ellipsis, 0, 0);
        }

        var trailing = LargestFit(path.Text.Length - matchEnd, keep => fits(Crop(path.Start, matchEnd + keep)));
        var end = matchEnd + trailing;
        var leading = LargestFit(path.Start, keep => fits(Crop(path.Start - keep, end)));
        return Crop(path.Start - leading, end);

        PathText Crop(int from, int to)
        {
            if (from > 0 && char.IsLowSurrogate(path.Text[from])) from--;
            if (to < path.Text.Length && char.IsLowSurrogate(path.Text[to])) to--;
            var prefix = from > 0 ? Ellipsis : "";
            var suffix = to < path.Text.Length ? Ellipsis : "";
            var mark = Math.Max(path.Start, from);
            return new PathText(prefix + path.Text[from..to] + suffix,
                prefix.Length + mark - from, matchEnd - mark);
        }
    }

    private static int LargestFit(int length, Func<int, bool> fits)
    {
        var best = 0;
        for (int low = 1, high = length; low <= high;)
        {
            var middle = low + (high - low) / 2;
            if (fits(middle))
            {
                best = middle;
                low = middle + 1;
            }
            else high = middle - 1;
        }
        return best;
    }
}
