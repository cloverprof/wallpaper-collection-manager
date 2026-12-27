using System.Text;

namespace WallArchivist.Classification;

/// <summary>
/// Manages committed gallery search filter chips independently from the live uncommitted input draft.
/// Editing, clearing, or pressing Esc in the search box mutates only <see cref="DraftText"/> and never
/// removes already-committed chips.
/// </summary>
internal sealed class SearchChipState
{
    private readonly List<string> _committed = [];
    private readonly HashSet<string> _committedKeys = new(StringComparer.Ordinal);
    private string _draftText = "";

    public IReadOnlyList<string> CommittedTokens => _committed;
    public bool HasCommitted => _committed.Count > 0;
    public string DraftText => _draftText;
    public bool HasAny => _committed.Count > 0 || !string.IsNullOrWhiteSpace(_draftText);

    public string EffectiveQuery
    {
        get
        {
            string draft = _draftText.Trim();
            if (_committed.Count == 0) return draft;
            string committed = string.Join(" ", _committed);
            return draft.Length == 0 ? committed : $"{committed} {draft}";
        }
    }

    public bool SetDraft(string? text)
    {
        string next = text ?? "";
        if (string.Equals(_draftText, next, StringComparison.Ordinal))
            return false;
        _draftText = next;
        return true;
    }

    public bool ClearDraft() => SetDraft("");

    public (bool ChipsChanged, bool DraftCleared) CommitDraft() => CommitText(_draftText);

    public (bool ChipsChanged, bool DraftCleared) CommitText(string? raw)
    {
        bool hadDraft = !string.IsNullOrEmpty(_draftText);
        bool chipsChanged = AddCommitted(raw);
        _draftText = "";
        return (chipsChanged, hadDraft);
    }

    public bool AddCommitted(string? raw)
    {
        bool changed = false;
        // A union is one chip: removing or de-duplicating its operators changes its meaning.
        var tokens = raw is not null && SearchSyntax.Branches(raw, 2).Count > 1
            ? [raw.Trim()] : SplitInputTokens(raw);
        foreach (string token in tokens)
        {
            if (IsEmptyFieldPrefix(token) || WallpaperSearchQuery.Parse(token, expandAliases: false).IsEmpty)
                continue;
            string key = NormalizeDedupeKey(token);
            if (_committedKeys.Add(key))
            {
                _committed.Add(token);
                changed = true;
            }
        }
        return changed;
    }

    private static bool IsEmptyFieldPrefix(string token)
    {
        string work = token.Trim();
        if (SearchSyntax.IsNegative(work)) work = work[1..];
        if (work.Length < 2 || (work[^1] != ':' && work[^1] != '：'))
            return false;
        return WallpaperSearchQuery.IsKnownFieldPrefix(work[..^1]);
    }

    public bool RemoveToken(string token)
    {
        string key = NormalizeDedupeKey(token);
        if (!_committedKeys.Remove(key))
            return false;
        int idx = _committed.FindIndex(t => string.Equals(NormalizeDedupeKey(t), key, StringComparison.Ordinal));
        if (idx >= 0) _committed.RemoveAt(idx);
        return true;
    }

    public bool ToggleChipToken(string token)
    {
        string normalized = token?.Trim() ?? "";
        if (normalized.Length == 0) return false;

        string key = NormalizeDedupeKey(normalized);
        if (_committedKeys.Contains(key))
            return RemoveToken(normalized);

        var draftTokens = SplitInputTokens(_draftText);
        int draftMatch = draftTokens.FindIndex(t => string.Equals(NormalizeDedupeKey(t), key, StringComparison.Ordinal));
        if (draftMatch >= 0)
        {
            draftTokens.RemoveAt(draftMatch);
            _draftText = string.Join(" ", draftTokens);
            return true;
        }

        return AddCommitted(normalized);
    }

    public bool ContainsActiveToken(string token)
    {
        string normalized = token?.Trim() ?? "";
        if (normalized.Length == 0) return false;
        string key = NormalizeDedupeKey(normalized);
        if (_committedKeys.Contains(key)) return true;
        return SplitInputTokens(_draftText)
            .Any(t => string.Equals(NormalizeDedupeKey(t), key, StringComparison.Ordinal));
    }

    public void ClearAll()
    {
        _committed.Clear();
        _committedKeys.Clear();
        _draftText = "";
    }

    public void LoadFromCombined(string? combined)
    {
        ClearAll();
        AddCommitted(combined);
    }

    public void ReplaceWithSingle(string? raw)
    {
        ClearAll();
        string trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0) return;

        // Keep multi-word display names together as a single chip when locating a wallpaper by name.
        if (trimmed.Any(char.IsWhiteSpace) && !trimmed.Contains('"', StringComparison.Ordinal))
            AddCommitted($"\"{trimmed}\"");
        else
            AddCommitted(trimmed);
    }

    public static string FormatDisplayValue(string token, out bool isNegated)
    {
        string work = SearchSyntax.NormalizeTokenOperators(token.Trim());
        isNegated = SearchSyntax.IsNegative(work);
        if (isNegated) work = work[1..];

        if (work.Length >= 2 && work[0] == '"' && work[^1] == '"')
            return work[1..^1];

        int colon = work.IndexOfAny([':', '：']);
        if (colon > 0 && colon < work.Length - 1)
        {
            string value = work[(colon + 1)..];
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                return $"{work[..(colon + 1)]}{value[1..^1]}";
        }
        return work;
    }

    public static List<string> SplitInputTokens(string? raw)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return tokens;

        var current = new StringBuilder();
        char closeQuote = '\0';

        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (closeQuote != '\0')
            {
                if (ch == closeQuote)
                {
                    closeQuote = '\0';
                    current.Append('"');
                    continue;
                }
            }
            else if (SearchSyntax.TryGetClosingQuote(ch, out char closing))
            {
                closeQuote = closing;
                current.Append('"');
                continue;
            }
            if (closeQuote == '\0' && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(SearchSyntax.NormalizeTokenOperators(current.ToString()));
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }

        if (current.Length > 0)
        {
            if (closeQuote != '\0') current.Append('"');
            tokens.Add(SearchSyntax.NormalizeTokenOperators(current.ToString()));
        }
        return tokens;
    }

    public static string NormalizeDedupeKey(string token)
    {
        string work = SearchSyntax.NormalizeTokenOperators(token.Trim());
        bool negated = SearchSyntax.IsNegative(work);
        if (negated) work = work[1..];

        if (work.Length >= 2 && work[0] == '"' && work[^1] == '"')
            work = work[1..^1].Trim();

        int colon = work.IndexOfAny([':', '：']);
        if (colon > 0 && colon < work.Length - 1)
        {
            string prefix = work[..colon].Trim();
            string value = work[(colon + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1].Trim();
            work = $"{prefix}:{value}";
        }

        string lower = work.ToLowerInvariant();
        return negated ? $"-{lower}" : lower;
    }
}
