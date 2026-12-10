using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using SmartFileLauncher.UI.Services;
using SmartFileLauncher.UI.Tests.Views;
using SmartFileLauncher.UI.ViewModels;
using Xunit;

namespace SmartFileLauncher.UI.Tests.Services;

public sealed class PathHighlightTrimmingTests
{
    private const string Path = @"C:\Users\ornek\OneDrive\Masaüstü\Projeler\rapor.pdf";
    private const string Query = @"ornek\onedrive\mas";

    [Theory]
    [InlineData(Path, Query, @"ornek\OneDrive\Mas")]
    [InlineData(Path, @"nek\\onedrive\mas", @"nek\OneDrive\Mas")]
    [InlineData(Path, @"prOjeler\RAPOR.pdf", @"Projeler\rapor.pdf")]
    [InlineData(Path, "\"C:\\Users\\ornek\\OneDrive\\Masaüstü\\Projeler\\rapor.pdf\"", Path)]
    [InlineData(@"C:\Users\ornek\OneDrive\Masaüstü", @"onedrive\masaüstü\", @"OneDrive\Masaüstü")]
    [InlineData(Path, @"onedrive\masaüstü\", @"OneDrive\Masaüstü\")]
    [InlineData(Path, @"D:\Users\ornek\onedrive\mas", "")]
    [InlineData(Path, "rapor", "")]
    public void HighlightsTheLiteralPathSpan(string path, string query, string expected)
    {
        var (start, length) = PathHighlightTrimming.FindMatch(path, query);
        Assert.Equal(expected, path.Substring(start, length));
    }

    [Theory]
    [InlineData(320, false)]
    [InlineData(100, true)]
    public Task PathMatchStaysVisibleInTheListAndCard(int width, bool wraps) => MainWindowNavigationTests.RunSta(() =>
    {
        var block = new TextBlock
        {
            Width = width,
            MaxHeight = wraps ? 28 : double.PositiveInfinity,
            LineHeight = wraps ? 14 : double.NaN,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 11,
            TextTrimming = wraps ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            LineStackingStrategy = wraps ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight,
            TextWrapping = wraps ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        PathHighlightTrimming.SetPath(block, Path);
        PathHighlightTrimming.SetQuery(block, Query);
        block.Measure(new Size(width, 100));
        block.Arrange(new Rect(0, 0, width, block.DesiredSize.Height));
        block.UpdateLayout();

        var mark = Assert.Single(block.Inlines.OfType<Run>(), run => run.FontWeight == FontWeights.Bold);
        Assert.Equal(@"ornek\OneDrive\Mas", mark.Text);
        if (wraps)
        {
            Assert.Contains("…", block.Text);
            var end = mark.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
            Assert.False(end.IsEmpty);
            Assert.InRange(end.Bottom, 0, block.ActualHeight + 0.5);
        }

        PathHighlightTrimming.SetQuery(block, null);
        Assert.Equal(Path, block.Text);
        Assert.DoesNotContain(block.Inlines.OfType<Run>(), run => run.FontWeight == FontWeights.Bold);
        return Task.CompletedTask;
    });

    [Fact]
    public void LongMatchThatCannotFitKeepsItsVisibleEndingMarked()
    {
        var cropped = PathHighlightTrimming.Trim(new(Path, 0, Path.Length), candidate => candidate.Text.Length <= 12);
        Assert.StartsWith("…", cropped.Text);
        Assert.Equal(Path[^11..], cropped.Text.Substring(cropped.Start, cropped.Length));
    }

    [Fact]
    public void ReusedResultSwitchesBetweenNameAndPathPresentation()
    {
        var result = new SearchResultViewModel { FullPath = Path, Location = "Projeler", HighlightQuery = "rapor" };
        Assert.Equal("rapor", result.NameHighlightQuery);
        Assert.Equal("Projeler", result.CardLocation);
        result.HighlightQuery = Query;
        Assert.Equal(Query, result.PathHighlightQuery);
        Assert.Null(result.NameHighlightQuery);
        Assert.Equal(Path, result.CardLocation);
        result.HighlightQuery = null;
        Assert.Null(result.PathHighlightQuery);
        Assert.Equal("Projeler", result.CardLocation);
    }
}
