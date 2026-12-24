using WallArchivist.Classification;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly SearchChipState _searchChips = new();
    private bool _suppressSearchTextChanged;

    private bool HasActiveSearchQuery =>
        _searchChips.HasCommitted
        || !string.IsNullOrEmpty(SearchBox?.Text)
        || !string.IsNullOrWhiteSpace(ViewModel?.SearchText);

    private void SetSearchBoxTextSilently(string text)
    {
        if (SearchBox is null) return;
        _suppressSearchTextChanged = true;
        try
        {
            if (!string.Equals(SearchBox.Text, text, StringComparison.Ordinal))
                SearchBox.Text = text;
        }
        finally
        {
            _suppressSearchTextChanged = false;
        }
    }

    private void HandleSearchBoxTextChanged()
    {
        if (_applyingSavedGalleryView || _suppressSearchTextChanged) return;
        string draft = SearchBox.Text ?? "";
        _searchChips.SetDraft(draft);
        if (string.IsNullOrEmpty(draft))
        {
            _searchDebounceTimer?.Stop();
            ApplyEffectiveSearchToViewModel(updateUi: true);
            return;
        }

        MarkFirstRunUserInteracted();
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                _searchDebounceTimer.Stop();
                if (_applyingSavedGalleryView || _suppressSearchTextChanged) return;
                _searchChips.SetDraft(SearchBox.Text);
                ApplyEffectiveSearchToViewModel(updateUi: true);
            };
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void CommitSearchBoxDraft(bool refocus)
    {
        _searchDebounceTimer?.Stop();
        var (chipsChanged, draftCleared) = _searchChips.CommitText(SearchBox.Text);
        if (chipsChanged) MarkFirstRunUserInteracted();
        SetSearchBoxTextSilently("");
        if (chipsChanged || draftCleared)
            ApplyEffectiveSearchToViewModel(updateUi: true);
        if (refocus)
            SearchBox.Focus(FocusState.Programmatic);
    }

    private void CommitSearchInput(string? raw, bool refocus)
    {
        _searchDebounceTimer?.Stop();
        if (_searchChips.AddCommitted(raw))
            MarkFirstRunUserInteracted();
        ApplyEffectiveSearchToViewModel(updateUi: true);
        if (refocus)
            SearchBox.Focus(FocusState.Programmatic);
    }

    private void ToggleSearchSyntaxChip(string token, out bool isPrefix)
    {
        string normalized = token?.Trim() ?? "";
        if (normalized.EndsWith(':') || normalized.EndsWith('：'))
        {
            isPrefix = true;
            string nextDraft = WallpaperSearchQuery.ToggleSyntaxToken(SearchBox.Text ?? "", normalized);
            _searchChips.SetDraft(nextDraft);
            SetSearchBoxTextSilently(nextDraft);
            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.Select(nextDraft.Length, 0);
            return;
        }

        isPrefix = false;
        _searchDebounceTimer?.Stop();
        if (_searchChips.ToggleChipToken(normalized))
        {
            MarkFirstRunUserInteracted();
            SetSearchBoxTextSilently(_searchChips.DraftText);
            ApplyEffectiveSearchToViewModel(updateUi: true);
        }
    }

    private void RemoveCommittedSearchChip(string token)
    {
        if (!_searchChips.RemoveToken(token)) return;
        ApplyEffectiveSearchToViewModel(updateUi: true);
    }

    private void ClearAllSearchState(bool updateUi = true)
    {
        _searchDebounceTimer?.Stop();
        bool changed = _searchChips.HasAny
            || !string.IsNullOrEmpty(SearchBox?.Text)
            || !string.IsNullOrEmpty(ViewModel?.SearchText);
        _searchChips.ClearAll();
        SetSearchBoxTextSilently("");
        if (changed)
            ApplyEffectiveSearchToViewModel(updateUi: updateUi);
    }

    private void SetSingleCommittedSearch(string? raw, bool updateUi = true)
    {
        _searchDebounceTimer?.Stop();
        _searchChips.ReplaceWithSingle(raw);
        SetSearchBoxTextSilently("");
        ApplyEffectiveSearchToViewModel(updateUi: updateUi);
    }

    private void AddCommittedSearchToken(string token, bool updateUi = true)
    {
        _searchDebounceTimer?.Stop();
        bool changed = _searchChips.AddCommitted(token);
        if (changed)
            ApplyEffectiveSearchToViewModel(updateUi: updateUi);
    }

    private void RestoreSearchStateFromCombined(string? combined, bool updateUi = false)
    {
        _searchDebounceTimer?.Stop();
        _searchChips.LoadFromCombined(combined);
        SetSearchBoxTextSilently("");
        ApplyEffectiveSearchToViewModel(updateUi: updateUi);
    }

    private void ApplyEffectiveSearchToViewModel(bool updateUi)
    {
        if (ViewModel is null) return;
        ViewModel.SearchText = _searchChips.EffectiveQuery;
        if (updateUi)
            UpdateUI(resetScroll: true);
    }
}
