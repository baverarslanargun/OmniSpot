namespace SmartFileLauncher.Core.Search;

internal static class PathSearchQuery
{
    internal static bool IsPath(string? query) => query?.Contains('\\') == true;
}
