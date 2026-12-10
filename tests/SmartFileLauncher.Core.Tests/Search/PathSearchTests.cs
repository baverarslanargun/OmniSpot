using SmartFileLauncher.Core.Filtering;
using SmartFileLauncher.Core.Index;
using SmartFileLauncher.Core.Search;
using Xunit;

namespace SmartFileLauncher.Core.Tests.Search;

public sealed class PathSearchTests
{
    [Theory]
    [InlineData(@"ornek\onedrive\mas", 5)]
    [InlineData(@"NEK\OneDrive\MAS", 5)]
    [InlineData(@"nek\onedrive\masaüstü\rap", 0)]
    [InlineData(@"nek\onedrive\masaüstü çalışma\rap", 1)]
    [InlineData(@"onedrive\mas", 8)]
    [InlineData(@"ornek\one\mas", 0)]
    [InlineData(@"ornek\Masaüstü", 0)]
    [InlineData(@"ornek\onedrive\mas\", 0)]
    [InlineData(@"çalışma\", 8)]
    [InlineData(@"\masaüstü çalışma\", 8)]
    [InlineData(@"C:\Users\ornek\OneDrive\Masaüstü Çalışma", 4)]
    [InlineData(@"C:\", 15)]
    [InlineData("\"C:\\Users\\ornek\\OneDrive\\Masaüstü Çalışma\\Rapor.pdf\"", 1)]
    [InlineData(@"C:\Users\ornek\OneDrive\Masaüstü Çalışma\Rapor.pdf\", 0)]
    [InlineData(@"C:\OneDrive\mas", 0)]
    [InlineData(@"D:\Users\ornek\OneDrive\mas", 0)]
    public void MatchesConsecutivePathPartsAndIncludesFolderContents(string query, int count)
    {
        using var index = BuildIndex();
        var view = ResultView.SearchDefault;
        var results = index.Search(query, 100, view);

        Assert.Equal(count, results.Count);
        Assert.Equal(count, index.CountMatches(query, view, null));
        Assert.Equal(count, results.Select(result => result.FullPath).Distinct().Count());
        if (query == @"ornek\onedrive\mas")
        {
            Assert.Contains(results, result => result.FullPath == @"C:\Users\ornek\OneDrive\Masaüstü Çalışma");
            Assert.Contains(results, result => result.FullPath == @"C:\Users\ornek\OneDrive\Masaüstü Çalışma\Alt\not.txt");
            Assert.Contains(results, result => result.FullPath == @"C:\Users\ornek\OneDrive\masraf.xlsx");
        }
    }

    [Theory]
    [InlineData(SortField.Name, false)]
    [InlineData(SortField.Size, true)]
    [InlineData(SortField.Modified, false)]
    [InlineData(SortField.Kind, true)]
    public void SearchCountAndPagesShareFiltersAndFolderScope(SortField field, bool descending)
    {
        using var index = BuildIndex();
        var engine = new SearchEngine(_ => new FileIndexReader([(index, [@"C:\Users\ornek"])]),
            new BasicTokenizer(), new BasicScoringStrategy(), literalNamesOnly: true);
        var view = new ResultView(new ItemFilter(Kind: FilterItemKind.FilesOnly), new ItemSort(field, descending))
        {
            Scope = @"C:\Users\ornek\OneDrive\Masaüstü Çalışma"
        };
        const string query = @"onedrive\mas";

        var results = engine.Search(query, 100, view);
        Assert.Equal(2, results.Count);
        Assert.Equal(2, engine.CountMatches(query, view));
        Assert.Equal(results[1].FullPath, Assert.Single(engine.SearchPage(query, 1, 1, view)).FullPath);
        Assert.Null(engine.SuggestQuery(query, view));
    }

    [Fact]
    public void CancelledPathQueryStopsBeforeCollectingResults()
    {
        using var index = BuildIndex();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            index.Search(@"\a", 10, ResultView.SearchDefault, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() =>
            index.CountMatches(@"\a", ResultView.SearchDefault, null, cancellation.Token));
    }

    private static FileIndex BuildIndex() => FileIndex.Build(@"C:\", 5,
    [
        Folder(5, 5, @"C:\"),
        Folder(100, 5, "Users"),
        Folder(101, 100, "ornek"),
        Folder(102, 101, "OneDrive"),
        Folder(103, 102, "Masaüstü Çalışma"),
        Folder(104, 103, "Alt"),
        File(105, 103, "Rapor.pdf"),
        File(106, 104, "not.txt"),
        File(107, 102, "masraf.xlsx"),
        Folder(200, 100, "baska"),
        Folder(201, 200, "OneDrive"),
        Folder(202, 201, "Masaüstü Çalışma"),
        File(203, 202, "Rapor.pdf"),
        Folder(204, 202, "Alt"),
        Folder(300, 101, "OneDriveYedek"),
        Folder(301, 300, "Masaüstü Çalışma")
    ]);

    private static IndexEntry Folder(ulong id, ulong parent, string name) =>
        new(id, parent, name, FileAttributes.Directory, 0, DateTime.UnixEpoch.Ticks);

    private static IndexEntry File(ulong id, ulong parent, string name) =>
        new(id, parent, name, FileAttributes.Archive, (long)id, DateTime.UnixEpoch.AddMinutes(id).Ticks);
}
