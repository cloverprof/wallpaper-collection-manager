using System.IO;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed class FilteredShuffleBag
{
    private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastPicked;

    public string? LastPicked => _lastPicked;

    public WallpaperInfo? PickNext(IReadOnlyList<WallpaperInfo> candidates, Func<int, int>? nextIndex = null,
        bool requireExistingFile = true)
    {
        if (candidates.Count == 0) return null;

        var eligible = new List<WallpaperInfo>(candidates.Count);
        foreach (var wp in candidates)
        {
            if (wp?.ProjectJsonPath is not { Length: > 0 } path) continue;
            if (requireExistingFile && (!Path.IsPathFullyQualified(path) || !File.Exists(path))) continue;
            eligible.Add(wp);
        }
        if (eligible.Count == 0) return null;

        if (eligible.Count == 1)
        {
            _lastPicked = eligible[0].ProjectJsonPath;
            _visited.Clear();
            _visited.Add(_lastPicked!);
            return eligible[0];
        }

        var unvisited = eligible.Where(w => !_visited.Contains(w.ProjectJsonPath!)).ToList();
        if (unvisited.Count == 0)
        {
            _visited.Clear();
            unvisited = eligible.Where(w => !string.Equals(w.ProjectJsonPath, _lastPicked, StringComparison.OrdinalIgnoreCase)).ToList();
            if (unvisited.Count == 0) unvisited = eligible;
        }

        int pick = nextIndex is not null ? Math.Clamp(nextIndex(unvisited.Count), 0, unvisited.Count - 1)
            : Random.Shared.Next(unvisited.Count);
        var chosen = unvisited[pick];
        _lastPicked = chosen.ProjectJsonPath;
        _visited.Add(_lastPicked!);
        return chosen;
    }

    public void Reset()
    {
        _visited.Clear();
        _lastPicked = null;
    }
}
