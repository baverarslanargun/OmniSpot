using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartFileLauncher.Core.Models;
using SmartFileLauncher.Core.Services;

namespace SmartFileLauncher.Core.Application.Search;

public sealed class SearchEvaluationLog
{
    private const int RecordedResults = 20;
    private const int RememberedSearches = 5;
    private static readonly TimeSpan OpenWindow = TimeSpan.FromMinutes(15);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly AsyncLocal<List<ProviderResponse>?> Capture = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly Func<bool> _enabled;
    private readonly string _applicationVersion;
    private readonly string _promptVersion;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeZoneInfo _timeZone;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly LinkedList<RecentSearch> _recent = new();

    public SearchEvaluationLog(
        string path,
        Func<bool> enabled,
        string applicationVersion,
        string promptVersion,
        Action<string>? log = null,
        Func<DateTimeOffset>? now = null,
        TimeZoneInfo? timeZone = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        _applicationVersion = applicationVersion;
        _promptVersion = promptVersion;
        _log = log;
        _now = now ?? (() => DateTimeOffset.Now);
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public string FilePath => _path;

    public ISearchApplicationService Wrap(ISearchApplicationService inner) =>
        new RecordingSearchService(inner ?? throw new ArgumentNullException(nameof(inner)), this);

    public void ObserveResponse(ProviderResponse response)
    {
        var capture = Capture.Value;
        if (capture == null) return;
        lock (capture) capture.Add(response);
    }

    public void RecordOpened(string path) => RecordOpen(path, false);

    public void RecordFolderOpened(string path) => RecordOpen(path, true);

    private void RecordOpen(string path, bool onlyShownResults)
    {
        if (string.IsNullOrEmpty(path) || !_enabled()) return;
        var now = _now();
        RecentSearch? search;
        int? rank;
        lock (_gate)
        {
            search = _recent.FirstOrDefault(entry => now - entry.Completed <= OpenWindow);
            if (search == null) return;
            var index = Array.FindIndex(search.Paths,
                candidate => string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase));
            rank = index < 0 ? null : index + 1;
        }
        if (onlyShownResults && rank == null) return;
        Append(new OpenRecord("open", search.Id, now, path, rank));
    }

    private async Task<SearchOutcome> SearchAsync(
        ISearchApplicationService inner,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.NaturalLanguageMode || !_enabled())
            return await inner.SearchAsync(request, cancellationToken).ConfigureAwait(false);

        var responses = new List<ProviderResponse>();
        var started = _now();
        Capture.Value = responses;
        SearchOutcome outcome;
        try
        {
            outcome = await inner.SearchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Capture.Value = null;
        }

        Record(request, outcome, responses, started);
        return outcome;
    }

    private void Record(SearchRequest request, SearchOutcome outcome, List<ProviderResponse> responses, DateTimeOffset started)
    {
        ProviderResponse[] captured;
        lock (responses) captured = responses.ToArray();
        var id = Guid.NewGuid().ToString("N");
        var view = request.View;
        var record = new SearchRecord(
            "search",
            id,
            started,
            _timeZone.Id,
            _applicationVersion,
            _promptVersion,
            request.Query,
            request.ReasoningEffort,
            request.MaxResults,
            view.Filter.IsActive,
            view.Sort.IsRelevance,
            view.Scope,
            outcome.Mode.ToString(),
            outcome.UsedFallback,
            outcome.FallbackReason,
            outcome.WarningMessage,
            outcome.AutoOpenPath,
            outcome.Results.Count,
            captured.Select(response => new ResponseRecord(response.Operation, response.Model, response.Content)).ToArray(),
            outcome.Results.Take(RecordedResults)
                .Select((result, index) => new ResultRecord(index + 1, result.FullPath, result.IsDirectory, result.Score))
                .ToArray());
        lock (_gate)
        {
            _recent.AddFirst(new RecentSearch(id, _now(), outcome.Results.Select(result => result.FullPath).ToArray()));
            while (_recent.Count > RememberedSearches) _recent.RemoveLast();
        }
        Append(record);
    }

    private void Append<T>(T record)
    {
        var line = JsonSerializer.Serialize(record, Json) + "\n";
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                File.AppendAllText(_path, line, Utf8);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.Invoke($"⚠️ AI arama kaydı yazılamadı: {failure.Message}");
        }
    }

    private sealed record RecentSearch(string Id, DateTimeOffset Completed, string[] Paths);

    private sealed record SearchRecord(
        string Kind,
        string Id,
        DateTimeOffset Time,
        string TimeZone,
        string ApplicationVersion,
        string PromptVersion,
        string Query,
        string? ReasoningEffort,
        int MaxResults,
        bool FilterActive,
        bool SortRelevance,
        string? Scope,
        string Mode,
        bool UsedFallback,
        string? FallbackReason,
        string? Warning,
        string? AutoOpenPath,
        int ResultCount,
        ResponseRecord[] Responses,
        ResultRecord[] Results);

    private sealed record ResponseRecord(string Operation, string Model, string Content);

    private sealed record ResultRecord(int Rank, string Path, bool IsDirectory, double Score);

    private sealed record OpenRecord(string Kind, string SearchId, DateTimeOffset Time, string Path, int? Rank);

    private sealed class RecordingSearchService(ISearchApplicationService inner, SearchEvaluationLog log)
        : ISearchApplicationService
    {
        public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
            log.SearchAsync(inner, request, cancellationToken);

        public Task<SearchOutcome> RefreshAsync(
            SearchRequest request,
            SearchOutcome previousOutcome,
            CancellationToken cancellationToken = default) =>
            inner.RefreshAsync(request, previousOutcome, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> LoadPageAsync(
            SearchRequest request,
            SearchOutcome outcome,
            int offset,
            int limit,
            CancellationToken cancellationToken = default) =>
            inner.LoadPageAsync(request, outcome, offset, limit, cancellationToken);

        public Task<int?> CountAsync(
            SearchRequest request,
            SearchOutcome outcome,
            CancellationToken cancellationToken = default) =>
            inner.CountAsync(request, outcome, cancellationToken);

        public Task<string?> SuggestAsync(
            SearchRequest request,
            SearchOutcome outcome,
            CancellationToken cancellationToken = default) =>
            inner.SuggestAsync(request, outcome, cancellationToken);
    }
}
