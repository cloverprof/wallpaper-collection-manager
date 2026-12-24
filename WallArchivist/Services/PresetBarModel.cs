namespace WallArchivist.Services;

internal sealed record PresetBarItem(
    string Id,
    string Name,
    bool IsLocked = false,
    string? Subtitle = null);

internal sealed record PresetBarMenuState(
    bool ShowSave,
    bool CanSave,
    bool ShowSaveAs,
    bool ShowRename,
    bool ShowOverwrite,
    bool ShowDelete);

/// <summary>
/// Pure-C# state and validation model backing <c>WallArchivist.Views.PresetBar</c>.
/// Keeps dirty-state, locked built-in rules, and preset-name validation unit-testable offline.
/// </summary>
internal sealed class PresetBarState
{
    public const int MaxNameLength = 64;

    public IReadOnlyList<PresetBarItem> Items { get; private set; } = [];
    public string? ActivePresetId { get; private set; }
    public bool IsDirty { get; private set; }

    public PresetBarItem? ActivePreset
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ActivePresetId)) return null;
            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Items[i].Id, ActivePresetId, StringComparison.OrdinalIgnoreCase))
                    return Items[i];
            }
            return null;
        }
    }

    public bool IsActiveLocked => ActivePreset?.IsLocked == true;

    public void Update(IReadOnlyList<PresetBarItem>? items, string? activePresetId, bool isDirty)
    {
        Items = items ?? [];
        ActivePresetId = string.IsNullOrWhiteSpace(activePresetId) ? null : activePresetId.Trim();
        IsDirty = ActivePreset is not null && isDirty;
    }

    public string GetDisplayName(string unsavedLabel)
    {
        var active = ActivePreset;
        if (active is null) return unsavedLabel;
        return IsDirty ? $"{active.Name} •" : active.Name;
    }

    public PresetBarMenuState ComputeMenuState()
    {
        var active = ActivePreset;
        if (active is null)
        {
            // Unsaved state: Save opens name prompt to save as a new preset.
            return new PresetBarMenuState(
                ShowSave: true,
                CanSave: true,
                ShowSaveAs: false,
                ShowRename: false,
                ShowOverwrite: false,
                ShowDelete: false);
        }

        if (active.IsLocked)
        {
            // Built-in locked preset: hide Save/Rename/Overwrite/Delete, allow Save As only.
            return new PresetBarMenuState(
                ShowSave: false,
                CanSave: false,
                ShowSaveAs: true,
                ShowRename: false,
                ShowOverwrite: false,
                ShowDelete: false);
        }

        // User-owned preset: full CRUD.
        return new PresetBarMenuState(
            ShowSave: true,
            CanSave: IsDirty,
            ShowSaveAs: true,
            ShowRename: true,
            ShowOverwrite: true,
            ShowDelete: true);
    }

    public static string NormalizeName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var chars = rawName.Trim().Where(static c => !char.IsControl(c)).ToArray();
        string cleaned = new string(chars).Trim();
        return cleaned.Length > MaxNameLength ? cleaned[..MaxNameLength].Trim() : cleaned;
    }

    /// <summary>
    /// Validates a candidate preset name against length, emptiness, and case-insensitive uniqueness.
    /// Returns a <see cref="UiText"/> error key when invalid, or <c>null</c> when valid.
    /// </summary>
    public static string? ValidateName(
        string? rawName,
        IEnumerable<PresetBarItem> existingItems,
        string? excludeId = null)
    {
        string name = NormalizeName(rawName);
        if (name.Length == 0)
            return "请输入预设名称。";

        foreach (var item in existingItems)
        {
            if (item is null) continue;
            if (!string.IsNullOrWhiteSpace(excludeId)
                && string.Equals(item.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(item.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                return "已存在同名预设。";
        }

        return null;
    }
}
