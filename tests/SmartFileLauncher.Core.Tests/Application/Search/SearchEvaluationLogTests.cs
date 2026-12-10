using System.Net;
using System.Text;
using System.Text.Json;
using SmartFileLauncher.Core.Application.Search;
using SmartFileLauncher.Core.Index;
using SmartFileLauncher.Core.Models;
using SmartFileLauncher.Core.Search;
using SmartFileLauncher.Core.Services;
using Xunit;

namespace SmartFileLauncher.Core.Tests.Application.Search;

public sealed class SearchEvaluationLogTests : IDisposable
{
    private const string Root = @"C:\Synthetic";
    private const string Intent = """
        {"mode":"keyword","target":"file","hard_extensions":[],"soft_extensions":[],"folders":[],"open":false}
        """;
    private const string Keywords = """
        {"anchors":[{"primary":"fatura","variants":[],"translations":[]}],"phrases":[],"context":[]}
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "omnispot-eval-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 11, 28, 10, 0, 0, TimeSpan.FromHours(3));
    private bool _enabled = true;
    private readonly List<string> _warnings = [];

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task AnAiSearchRecordsTheQueryTheProviderAnswersAndTheShownResults()
    {
        using var index = Build("Belgeler/fatura-ekim.pdf", "Belgeler/fatura-kasim.pdf", "Notlar/liste.txt");
        var log = CreateLog();
        using var session = new Session(index, log, Intent, Keywords);

        var outcome = await session.Service.SearchAsync(new SearchRequest("fatura belgeleri", true, true, 100));

        var record = Assert.Single(Lines());
        Assert.Equal("search", record.GetProperty("kind").GetString());
        Assert.Equal("fatura belgeleri", record.GetProperty("query").GetString());
        Assert.NotEmpty(outcome.Results);
        Assert.Equal("1.2.0+test", record.GetProperty("applicationVersion").GetString());
        Assert.Equal(IntentParser.PromptVersion, record.GetProperty("promptVersion").GetString());
        Assert.Matches("^[0-9a-f]{12}$", IntentParser.PromptVersion);
        Assert.Equal(_now, record.GetProperty("time").GetDateTimeOffset());
        Assert.Equal("Advanced", record.GetProperty("mode").GetString());
        var responses = record.GetProperty("responses").EnumerateArray()
            .ToDictionary(response => response.GetProperty("operation").GetString()!,
                response => response.GetProperty("content").GetString());
        Assert.Equal(Intent, responses["Intent"]);
        Assert.Equal(Keywords, responses["Keyword"]);
        var shown = record.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(outcome.Results.Count, record.GetProperty("resultCount").GetInt32());
        Assert.Equal(outcome.Results.Select(result => result.FullPath),
            shown.Select(result => result.GetProperty("path").GetString()));
        Assert.Equal(Enumerable.Range(1, shown.Length), shown.Select(result => result.GetProperty("rank").GetInt32()));
        Assert.Equal(outcome.Results[0].Score, shown[0].GetProperty("score").GetDouble());
    }

    [Fact]
    public async Task RecordedAnswersReplayToTheSameResults()
    {
        using var index = Build("Belgeler/fatura-ekim.pdf", "Belgeler/fatura-kasim.pdf", "Arsiv/eski-fatura.txt");
        var log = CreateLog();
        using var session = new Session(index, log, Intent, Keywords);
        var original = await session.Service.SearchAsync(new SearchRequest("fatura listesi", true, true, 100));

        var record = Assert.Single(Lines());
        var answers = record.GetProperty("responses").EnumerateArray()
            .ToDictionary(response => response.GetProperty("operation").GetString()!,
                response => response.GetProperty("content").GetString()!);
        using var replay = new Session(index, null, answers["Intent"], answers["Keyword"]);
        var replayed = await replay.Service.SearchAsync(new SearchRequest(record.GetProperty("query").GetString()!, true, true, 100));

        Assert.NotEmpty(original.Results);
        Assert.Equal(original.Results.Select(result => (result.FullPath, result.Score)),
            replayed.Results.Select(result => (result.FullPath, result.Score)));
    }

    [Fact]
    public async Task DisabledLogsStandardSearchesAndRefreshesWriteNothing()
    {
        using var index = Build("Belgeler/fatura.pdf");
        var log = CreateLog();
        using var session = new Session(index, log, Intent, Keywords);

        _enabled = false;
        await session.Service.SearchAsync(new SearchRequest("fatura belgesi", true, true, 100));
        Assert.False(File.Exists(log.FilePath));

        _enabled = true;
        await session.Service.SearchAsync(new SearchRequest("fatura", false, true, 100));
        Assert.False(File.Exists(log.FilePath));

        var request = new SearchRequest("fatura belgesi", true, true, 100);
        var outcome = await session.Service.SearchAsync(request);
        await session.Service.RefreshAsync(request, outcome);
        Assert.Single(Lines());
        Assert.Equal(4, session.ProviderCalls);
    }

    [Fact]
    public async Task AnOpenedResultIsTiedToTheLatestSearchWithItsRank()
    {
        using var index = Build("Belgeler/fatura-ekim.pdf", "Belgeler/fatura-kasim.pdf");
        var log = CreateLog();
        using var session = new Session(index, log, Intent, Keywords);
        var outcome = await session.Service.SearchAsync(new SearchRequest("fatura", true, true, 100));
        var searchId = Assert.Single(Lines()).GetProperty("id").GetString();

        _now = _now.AddMinutes(2);
        log.RecordOpened(outcome.Results[1].FullPath.ToUpperInvariant());
        log.RecordOpened(@"C:\Baska\yer.txt");
        _now = _now.AddMinutes(16);
        log.RecordOpened(outcome.Results[0].FullPath);

        var opens = Lines().Skip(1).ToArray();
        Assert.Equal(2, opens.Length);
        Assert.All(opens, open =>
        {
            Assert.Equal("open", open.GetProperty("kind").GetString());
            Assert.Equal(searchId, open.GetProperty("searchId").GetString());
        });
        Assert.Equal(2, opens[0].GetProperty("rank").GetInt32());
        Assert.False(opens[1].TryGetProperty("rank", out _));
        Assert.Equal(@"C:\Baska\yer.txt", opens[1].GetProperty("path").GetString());
    }

    [Fact]
    public async Task OnlyFoldersShownInTheResultsCountAsOpenedFolders()
    {
        using var index = Build("Faturalar/2026/ekim.pdf", "Faturalar/2025/eylul.pdf");
        var log = CreateLog();
        const string keywords = """
            {"anchors":[{"primary":"faturalar","variants":[],"translations":[]}],"phrases":[],"context":[]}
            """;
        using var session = new Session(index, log, Intent.Replace("\"file\"", "\"folder\""), keywords);
        var outcome = await session.Service.SearchAsync(new SearchRequest("faturalar klasörü", true, true, 100));
        var folder = Assert.Single(outcome.Results, result => result.IsDirectory).FullPath;

        log.RecordFolderOpened(folder + @"\2026");
        log.RecordFolderOpened(folder);

        var open = Assert.Single(Lines().Skip(1));
        Assert.Equal(folder, open.GetProperty("path").GetString());
        Assert.True(open.GetProperty("rank").GetInt32() >= 1);
    }

    [Fact]
    public async Task AFailedWriteNeverBreaksTheSearch()
    {
        Directory.CreateDirectory(_directory);
        var blocker = Path.Combine(_directory, "dosya");
        File.WriteAllText(blocker, "");
        using var index = Build("Belgeler/fatura.pdf");
        var log = new SearchEvaluationLog(Path.Combine(blocker, "alt", "searches.jsonl"), () => _enabled,
            "1.2.0+test", IntentParser.PromptVersion, _warnings.Add, () => _now);
        using var session = new Session(index, log, Intent, Keywords);

        var outcome = await session.Service.SearchAsync(new SearchRequest("fatura belgesi", true, true, 100));
        log.RecordOpened(outcome.Results[0].FullPath);

        Assert.NotEmpty(outcome.Results);
        Assert.Equal(2, _warnings.Count);
        Assert.All(_warnings, warning => Assert.StartsWith("⚠️ AI arama kaydı yazılamadı", warning));
    }

    [Fact]
    public async Task TheRecorderForwardsPagesCountsAndSuggestions()
    {
        var inner = new FixedService();
        var service = CreateLog().Wrap(inner);
        var request = new SearchRequest("faturs", false, true, 100);
        var outcome = new SearchOutcome([], SearchExecutionMode.Standard, false, null, null, null, null);

        Assert.Equal("fatura", await service.SuggestAsync(request, outcome));
        Assert.Equal(7, await service.CountAsync(request, outcome));
        Assert.Same(inner.Page, await service.LoadPageAsync(request, outcome, 10, 5));
        Assert.Same(inner.Refreshed, await service.RefreshAsync(request, outcome));
    }

    private SearchEvaluationLog CreateLog() =>
        new(Path.Combine(_directory, "evaluation", "searches.jsonl"), () => _enabled, "1.2.0+test",
            IntentParser.PromptVersion, _warnings.Add, () => _now, TimeZoneInfo.Utc);

    private JsonElement[] Lines()
    {
        var path = Path.Combine(_directory, "evaluation", "searches.jsonl");
        return File.ReadAllLines(path, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    private static FileIndex Build(params string[] files)
    {
        const ulong root = 5;
        var entries = new List<IndexEntry> { new(root, root, ".", FileAttributes.Directory, 0, 0, 0) };
        var folders = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [""] = root };
        var ticks = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc).Ticks;
        ulong next = 16;
        foreach (var path in files)
        {
            var names = path.Split('/');
            var parent = "";
            foreach (var name in names[..^1])
            {
                var folder = parent.Length == 0 ? name : parent + "/" + name;
                if (!folders.ContainsKey(folder))
                {
                    folders[folder] = next++;
                    entries.Add(new(folders[folder], folders[parent], name, FileAttributes.Directory, 0, 0, 0));
                }
                parent = folder;
            }
            entries.Add(new(next++, folders[parent], names[^1], FileAttributes.Archive, 1024, ticks, ticks));
        }
        return FileIndex.Build(Root, root, entries);
    }

    private sealed class Session : IDisposable
    {
        private readonly HttpClient _intentClient;
        private readonly HttpClient _keywordClient;
        private readonly CompletionHandler _intent;
        private readonly CompletionHandler _keywords;

        internal Session(FileIndex index, SearchEvaluationLog? log, string intent, string keywords)
        {
            _intent = new CompletionHandler(intent);
            _keywords = new CompletionHandler(keywords);
            _intentClient = new HttpClient(_intent);
            _keywordClient = new HttpClient(_keywords);
            var parser = new IntentParser(_intentClient, _keywordClient,
                nowProvider: () => new DateTimeOffset(2026, 11, 28, 7, 0, 0, TimeSpan.Zero),
                timeZone: TimeZoneInfo.Utc, model: "qwen/qwen3.8-27b",
                responseObserver: log == null ? null : log.ObserveResponse);
            var reader = new FileIndexReader([(index, null)]);
            var tokenizer = new BasicTokenizer();
            var scoring = new BasicScoringStrategy();
            var standard = new SearchEngine(_ => reader, tokenizer, scoring, literalNamesOnly: true);
            var advanced = new AdvancedSearchEngine(_ => reader, tokenizer, scoring);
            ISearchApplicationService service = new SearchApplicationService(standard.Search, advanced.Search,
                parser.ParseWithGroqAsync, parser.ParseIntent);
            Service = log == null ? service : log.Wrap(service);
        }

        internal ISearchApplicationService Service { get; }

        internal int ProviderCalls => _intent.Calls + _keywords.Calls;

        public void Dispose()
        {
            _intentClient.Dispose();
            _keywordClient.Dispose();
        }
    }

    private sealed class CompletionHandler(string payload) : HttpMessageHandler
    {
        internal int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var response = JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content = payload } } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FixedService : ISearchApplicationService
    {
        internal readonly IReadOnlyList<SearchResult> Page = [new SearchResult { Name = "a", FullPath = @"C:\a" }];
        internal readonly SearchOutcome Refreshed = new([], SearchExecutionMode.Advanced, false, null, null, null, null);

        public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SearchOutcome> RefreshAsync(SearchRequest request, SearchOutcome previousOutcome,
            CancellationToken cancellationToken = default) => Task.FromResult(Refreshed);

        public Task<IReadOnlyList<SearchResult>> LoadPageAsync(SearchRequest request, SearchOutcome outcome, int offset,
            int limit, CancellationToken cancellationToken = default) => Task.FromResult(Page);

        public Task<int?> CountAsync(SearchRequest request, SearchOutcome outcome,
            CancellationToken cancellationToken = default) => Task.FromResult<int?>(7);

        public Task<string?> SuggestAsync(SearchRequest request, SearchOutcome outcome,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>("fatura");
    }
}
