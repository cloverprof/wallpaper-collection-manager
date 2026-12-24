namespace WallArchivist.Classification;

internal sealed class LibraryUndoManager
{
    public const int MaxEntries = 20;

    private sealed record UndoEntry(long Token, string Description, Action Undo);

    private readonly LinkedList<UndoEntry> _stack = new();
    private long _nextToken;

    public int Count => _stack.Count;
    public bool CanUndo => _stack.Count > 0;
    public string? PeekDescription => _stack.Last?.Value.Description;
    public long? PeekToken => _stack.Last?.Value.Token;

    public bool MatchesTop(long? token) =>
        token is { } expected && _stack.Last is { Value.Token: var top } && top == expected;

    public void Push(string description, Action undo)
    {
        if (string.IsNullOrWhiteSpace(description) || undo is null) return;
        _stack.AddLast(new UndoEntry(++_nextToken, description, undo));
        while (_stack.Count > MaxEntries)
            _stack.RemoveFirst();
    }

    public bool TryUndoIfMatches(long? token, out string description)
    {
        if (!MatchesTop(token))
        {
            description = "";
            return false;
        }
        return TryUndo(out description);
    }

    public bool TryUndo(out string description)
    {
        if (_stack.Last is not { } node)
        {
            description = "";
            return false;
        }
        _stack.RemoveLast();
        description = node.Value.Description;
        node.Value.Undo();
        return true;
    }

    public void Clear() => _stack.Clear();
}
