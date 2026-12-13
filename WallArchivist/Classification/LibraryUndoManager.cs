namespace WallArchivist.Classification;

internal sealed class LibraryUndoManager
{
    public const int MaxEntries = 20;

    private sealed record UndoEntry(string Description, Action Undo);

    private readonly LinkedList<UndoEntry> _stack = new();

    public int Count => _stack.Count;
    public bool CanUndo => _stack.Count > 0;
    public string? PeekDescription => _stack.Last?.Value.Description;

    public void Push(string description, Action undo)
    {
        if (string.IsNullOrWhiteSpace(description) || undo is null) return;
        _stack.AddLast(new UndoEntry(description, undo));
        while (_stack.Count > MaxEntries)
            _stack.RemoveFirst();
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
