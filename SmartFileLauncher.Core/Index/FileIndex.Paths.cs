using SmartFileLauncher.Core.Filtering;
using SmartFileLauncher.Core.Models;

namespace SmartFileLauncher.Core.Index;

public sealed partial class FileIndex
{
    private IReadOnlyList<SearchResult> SearchPaths(string query, int offset, int limit, ResultView view,
        IReadOnlyList<string>? scope, CancellationToken cancellationToken)
    {
        _lock.EnterReadLock();
        try
        {
            var paths = FindPathRows(query, cancellationToken);
            if (paths is null) return [];
            var window = (int)Math.Min(int.MaxValue, (long)offset + limit);
            var rows = Collect(null, window, view, ResolveScope(scope, view.Scope), cancellationToken, paths);
            if (rows.Count <= offset) return [];
            var results = new SearchResult[rows.Count - offset];
            for (var i = 0; i < results.Length; i++) results[i] = ToResult(rows[offset + i]);
            return results;
        }
        finally { _lock.ExitReadLock(); }
    }

    private int CountPaths(string query, ResultView view, IReadOnlyList<string>? scope,
        CancellationToken cancellationToken)
    {
        _lock.EnterReadLock();
        try
        {
            var paths = FindPathRows(query, cancellationToken);
            if (paths is null) return 0;
            var order = paths.Candidates ?? _byName;
            var scopeRows = ResolveScope(scope, view.Scope);
            var filter = view.Filter;
            var needsName = filter.Categories != FileFilterCategory.None;
            var now = DateTime.Now;
            var count = 0;
            for (var i = 0; i < order.Count; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var row = order.Rows[i];
                if (paths.Contains(row) && AcceptsMatchedRow(row, filter, needsName, scopeRows, now)) count++;
            }
            return count;
        }
        finally { _lock.ExitReadLock(); }
    }

    private PathRows? FindPathRows(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = query.Trim();
        if (text is ['"', .., '"']) text = text[1..^1];
        var onVolume = text.StartsWith(RootPath, StringComparison.OrdinalIgnoreCase);
        if (!onVolume && Path.IsPathFullyQualified(text)) return null;

        var firstComplete = onVolume || text.StartsWith('\\');
        var lastComplete = text.EndsWith('\\');
        var relative = onVolume ? text[RootPath.Length..] : text;
        var parts = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Select(IndexNames.FoldQuery).ToArray();
        if (parts.Length == 0) return new PathRows(null, null, _parent);

        var last = parts[^1];
        var suffixOnly = parts.Length == 1 && !firstComplete;
        var nameOrder = _byName;
        ulong[]? suffixNames = null;
        if (suffixOnly)
        {
            suffixNames = _names.Match(last, cancellationToken);
            nameOrder = SparseOrder(suffixNames, cancellationToken) ?? nameOrder;
        }

        var hits = new List<uint>();
        var includesFolder = false;
        var start = suffixOnly ? 0 : LowerBoundPathName(last);
        for (var i = start; i < nameOrder.Count; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = nameOrder.Rows[i];
            var name = _names.Scanned(_name[row]);
            if (suffixOnly)
            {
                if (!IsMatchedName(suffixNames!, _name[row]) || !EndsWithPathPart(name, last)) continue;
            }
            else
            {
                if (name.Length < last.Length || IndexNames.CompareIgnoreCase(name[..last.Length], last) != 0) break;
                if (lastComplete && name.Length != last.Length) continue;
            }

            if (row == _root || (lastComplete && !IsDirectory(row)) ||
                !MatchesPathParents(row, parts, firstComplete, onVolume)) continue;
            hits.Add(row);
            includesFolder |= IsDirectory(row);
        }

        if (hits.Count == 0) return null;
        if (!includesFolder) return new PathRows(new RowOrder(hits.ToArray(), hits.Count), null, _parent);
        var membership = new byte[_count];
        foreach (var row in hits) membership[row] = PathRows.Included;
        return new PathRows(null, membership, _parent);
    }

    private int LowerBoundPathName(byte[] name)
    {
        var low = 0;
        var high = _byName.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (IndexNames.CompareIgnoreCase(_names.Scanned(_name[_byName.Rows[middle]]), name) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private bool MatchesPathParents(uint row, byte[][] parts, bool firstComplete, bool onVolume)
    {
        var parent = _parent[row];
        for (var part = parts.Length - 2; part >= 0; part--)
        {
            if (parent == _root || parent == NoRow) return false;
            var name = _names.Scanned(_name[parent]);
            var matches = part == 0 && !firstComplete
                ? EndsWithPathPart(name, parts[part])
                : IndexNames.CompareIgnoreCase(name, parts[part]) == 0;
            if (!matches) return false;
            parent = _parent[parent];
        }
        return !onVolume || parent == _root;
    }

    private static bool EndsWithPathPart(ReadOnlySpan<byte> name, ReadOnlySpan<byte> part) =>
        name.Length >= part.Length && IndexNames.CompareIgnoreCase(name[^part.Length..], part) == 0;

    private sealed class PathRows(RowOrder? candidates, byte[]? membership, uint[] parents)
    {
        internal const byte Included = 2;
        private const byte Excluded = 1;
        internal RowOrder? Candidates { get; } = candidates;

        internal bool Contains(uint row)
        {
            if (membership is null) return true;
            var ancestor = row;
            while (ancestor != NoRow && membership[ancestor] == 0) ancestor = parents[ancestor];
            var state = ancestor == NoRow ? Excluded : membership[ancestor];
            for (var at = row; at != ancestor; at = parents[at]) membership[at] = state;
            return state == Included;
        }
    }
}
