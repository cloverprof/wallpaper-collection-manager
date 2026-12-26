namespace WallArchivist.Services;

/// <summary>One submitted search. Re-fetching a page replaces that page and its successors.</summary>
internal sealed class WorkshopAliasPageHistory
{
    private const int MaxIds = 3072;
    private const int MaxPages = 32;
    private readonly HashSet<ulong> _seen = [];
    private sealed record HistoryPage(uint Page, ulong[] Ids, IReadOnlyDictionary<string, string>? Cursors);
    private readonly List<HistoryPage> _pages = [];

    public IReadOnlyDictionary<string, string>? CursorsFor(uint page)
    {
        for (int i = _pages.Count - 1; i >= 0; i--)
            if (_pages[i].Page + 1 == page) return _pages[i].Cursors;
        return null;
    }

    public void Clear()
    {
        _seen.Clear();
        _pages.Clear();
    }

    public WorkshopMultiAliasPage Accept(WorkshopMultiAliasPage result)
    {
        var page = result.Page;
        while (_pages.Count > 0 && _pages[^1].Page >= page.Page)
            Forget(_pages.Count - 1);

        IReadOnlyList<WorkshopBrowseItem> items = page.Items;
        if (_seen.Count > 0 && items.Any(item => _seen.Contains(item.Id)))
            items = items.Where(item => !_seen.Contains(item.Id)).ToArray();

        int count = Math.Min(items.Count, MaxIds);
        while (_pages.Count >= MaxPages || _seen.Count + count > MaxIds)
            Forget(0);
        var ids = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = items[i].Id;
            _seen.Add(ids[i]);
        }
        _pages.Add(new(page.Page, ids, result.NextCursorsByAlias));

        if (items.Count == page.Items.Count) return result;
        return result with
        {
            Page = page with { Items = items, IsClientFiltered = true },
            MatchedAliasesByItemId = items.ToDictionary(i => i.Id, i => result.MatchedAliasesByItemId[i.Id])
        };
    }

    private void Forget(int index)
    {
        foreach (ulong id in _pages[index].Ids) _seen.Remove(id);
        _pages.RemoveAt(index);
    }
}
