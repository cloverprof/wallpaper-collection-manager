using WallArchivist.Classification;

namespace WallArchivist.Services;

public enum TagOrganizerDimension
{
    Rating = 0,
    Style = 1,
    WorkCharacter = 2,
    Scenery = 3,
    CustomTag = 4,
    WallpaperSet = 5,
    ObjectElement = 6
}

public enum TagOrganizerMode
{
    MultiSelect = 0,
    Brush = 1
}

public enum TagOrganizerChipTriState
{
    None = 0,
    Some = 1,
    All = 2
}

public enum TagOrganizerEscapeAction
{
    None = 0,
    ExitBrushToMultiSelect = 1,
    ExitOrganizer = 2
}

internal sealed record TagOrganizerValue(
    TagOrganizerDimension Dimension,
    string Id,
    string Label,
    FacetKey? FacetKey = null,
    FacetKey? ParentWorkKey = null,
    Guid? SetId = null,
    ArchiveRating? Rating = null,
    WallpaperRatingFilter? RatingFlags = null,
    string? StyleId = null,
    string? Group = null,
    int Count = 0,
    bool IsCreateNew = false,
    bool IsRestoreRating = false);

internal sealed record TagOrganizerCardDisplay(
    string DimensionText,
    bool IsEmpty,
    bool IsModified,
    bool IsPendingRemoval,
    string? PendingRemovalLabel,
    bool IsBrushHovered,
    string? BrushHoverLabel,
    bool PendingRemovalWasRemoved = false);

internal readonly record struct TagOrganizerStandardGroup(string GroupName, string[] Tags);

internal static class TagOrganizerTaxonomy
{
    internal static readonly TagOrganizerDimension[] AllDimensions =
    [
        TagOrganizerDimension.Rating,
        TagOrganizerDimension.Style,
        TagOrganizerDimension.WorkCharacter,
        TagOrganizerDimension.Scenery,
        TagOrganizerDimension.ObjectElement,
        TagOrganizerDimension.CustomTag,
        TagOrganizerDimension.WallpaperSet
    ];

    /// <summary>
    /// 4 curated objective custom-tag groups confirmed in #507 / docs/AI-Classification.md.
    /// </summary>
    internal static readonly TagOrganizerStandardGroup[] StandardCustomTagGroups =
    [
        new("构图与桌面适配",
            ["左侧留白", "右侧留白", "居中满屏", "无人风景", "单人近景", "单人全身", "双人", "群像", "背影"]),
        new("公共场合安全度",
            ["全年龄", "轻度", "大尺度", "R-18"]),
        new("时间、天气与季节",
            ["白天", "夕阳黄昏", "夜景星空", "室内灯光", "雨天", "雪景", "樱花春", "海边夏", "枫叶秋", "晴空云海"]),
        new("高频画面元素与服饰",
            ["泳装", "校服", "和服汉服", "礼服", "女仆装", "机能战术", "机甲", "兽耳", "翅膀光环", "乐器", "雨伞", "花海", "水面反射", "夜景霓虹"])
    ];

    internal static readonly (string GroupName, string[] StyleIds)[] StyleGroups =
    [
        ("构图与人数", ["grand-epic", "character-closeup", "duo-group"]),
        ("绘画与表现", ["ornate-painterly", "anime-fresh", "chinese-ink", "photorealistic", "minimal-abstract", "pixel-retro"]),
        ("题材与场景", ["scifi-mecha", "high-fantasy", "dark-gothic", "urban-city", "nature-ecology"]),
        ("其他", [VisualStyleTaxonomy.UnclassifiedId])
    ];

    internal static string CustomTagId(string raw) => TextKey.Normalize(raw);

    internal static FacetKey CustomTagKey(string raw) => new(FacetKind.Custom, CustomTagId(raw));

    internal static TagOrganizerValue CreateCustomTagValue(string rawLabel, int count = 0, string? group = null)
    {
        string trimmed = rawLabel.Trim();
        string id = CustomTagId(trimmed);
        return new TagOrganizerValue(
            TagOrganizerDimension.CustomTag,
            id,
            trimmed,
            FacetKey: new FacetKey(FacetKind.Custom, id),
            Group: group,
            Count: count);
    }

    internal static string DimensionLabel(TagOrganizerDimension dimension) => dimension switch
    {
        TagOrganizerDimension.Rating => UiText.Get("分级"),
        TagOrganizerDimension.Style => UiText.Get("画风"),
        TagOrganizerDimension.WorkCharacter => UiText.Get("作品与角色"),
        TagOrganizerDimension.Scenery => UiText.Get("景色"),
        TagOrganizerDimension.ObjectElement => UiText.Get("物体/元素"),
        TagOrganizerDimension.CustomTag => UiText.Get("自定义标签"),
        TagOrganizerDimension.WallpaperSet => UiText.Get("壁纸集"),
        _ => dimension.ToString()
    };

    internal static bool IsMultiValue(TagOrganizerDimension dimension) =>
        dimension != TagOrganizerDimension.Rating;

    internal static int MaxRecentCount(TagOrganizerDimension dimension) =>
        dimension == TagOrganizerDimension.WorkCharacter ? 6 : 8;

    internal static TagOrganizerDimension Cycle(TagOrganizerDimension current, int delta)
    {
        int len = AllDimensions.Length;
        int curIdx = Array.IndexOf(AllDimensions, current);
        if (curIdx < 0) curIdx = 0;
        int idx = (curIdx + delta) % len;
        if (idx < 0) idx += len;
        return AllDimensions[idx];
    }

    internal static TagOrganizerValue[] RatingValues()
    {
        var tiers = RatingLabels.AssignTiers;
        var result = new TagOrganizerValue[tiers.Count];
        for (int i = 0; i < tiers.Count; i++)
        {
            var tier = tiers[i];
            result[i] = new TagOrganizerValue(
                TagOrganizerDimension.Rating,
                WallpaperContentRatings.ToStableId(tier.AssignAs),
                tier.Label,
                Rating: tier.AssignAs,
                RatingFlags: tier.Flags);
        }
        return result;
    }

    internal static TagOrganizerValue RestoreRatingValue() =>
        new(TagOrganizerDimension.Rating, "restore", UiText.Get("恢复工坊原分级"), IsRestoreRating: true);
}

internal static class TagOrganizerLayout
{
    // Tuned for 7 dimensions (with ObjectElement) so every dimension tab + right controls remain unclipped.
    internal const double CollapseDimensionsBreakpoint = 860.0;
    internal const double CollapseDimensionsBreakpointEnglish = 1020.0;
    internal const double HideStatusTextBreakpoint = 560.0;

    internal static bool ShouldCollapseDimensions(double width, bool isEnglish = false) =>
        width > 0 && width < (isEnglish ? CollapseDimensionsBreakpointEnglish : CollapseDimensionsBreakpoint);

    internal static bool ShouldHideStatusText(double width) =>
        width is > 0 and < HideStatusTextBreakpoint;

    /// <summary>
    /// Collapses quick-value chips from the right into the "More" dropdown while keeping
    /// keyboard shortcuts 1-9 bound to the original uncollapsed order.
    /// </summary>
    internal static int ComputeVisibleChipCount(
        double availableWidth,
        IReadOnlyList<double> chipWidths,
        double moreButtonWidth,
        double spacing = 6,
        double moreGap = 6)
    {
        int total = chipWidths.Count;
        if (total == 0) return 0;

        double totalNeeded = 0;
        for (int i = 0; i < total; i++)
            totalNeeded += Math.Max(0, chipWidths[i]) + (i == 0 ? 0 : spacing);
        if (totalNeeded + (moreButtonWidth > 0 ? moreGap + moreButtonWidth : 0) <= availableWidth)
            return total;

        double budget = availableWidth - Math.Max(0, moreButtonWidth) - moreGap;
        double used = 0;
        int visible = 0;
        for (int i = 0; i < total; i++)
        {
            double width = Math.Max(0, chipWidths[i]);
            double nextUsed = used + (visible == 0 ? 0 : spacing) + width;
            if (nextUsed > budget)
                break;
            used = nextUsed;
            visible++;
        }
        return visible;
    }
}

internal sealed class TagOrganizerState
{
    private readonly record struct PendingRemovalEntry(string Label, bool WasRemoved, TagOrganizerDimension Dimension);

    private readonly Dictionary<TagOrganizerDimension, List<TagOrganizerValue>> _recents = new();
    private readonly Dictionary<TagOrganizerDimension, TagOrganizerValue?> _brushTargets = new();
    private readonly HashSet<string> _modifiedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingRemovalEntry> _pendingRemoval = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsActive { get; private set; }
    internal TagOrganizerDimension Dimension { get; private set; } = TagOrganizerDimension.Rating;
    internal TagOrganizerMode Mode { get; private set; } = TagOrganizerMode.MultiSelect;
    internal bool BrushMatureDowngradeConfirmed { get; set; }

    internal int ModifiedCount => _modifiedKeys.Count;
    internal int PendingRemovalCount => _pendingRemoval.Count;
    internal IReadOnlyCollection<string> PendingRemovalKeys => _pendingRemoval.Keys;

    internal TagOrganizerValue? ActiveBrushTarget
    {
        get => _brushTargets.GetValueOrDefault(Dimension);
        set => _brushTargets[Dimension] = value;
    }

    internal void Enter(TagOrganizerDimension? initialDimension = null, TagOrganizerMode initialMode = TagOrganizerMode.MultiSelect)
    {
        IsActive = true;
        if (initialDimension is { } dim)
            Dimension = dim;
        Mode = initialMode;
        BrushMatureDowngradeConfirmed = false;
        _modifiedKeys.Clear();
        _pendingRemoval.Clear();
    }

    internal void Exit()
    {
        IsActive = false;
        Mode = TagOrganizerMode.MultiSelect;
        BrushMatureDowngradeConfirmed = false;
        _modifiedKeys.Clear();
        _pendingRemoval.Clear();
        _recents.Clear();
        _brushTargets.Clear();
    }

    /// <summary>
    /// Switching dimension intentionally preserves pending-removal placeholders so the grid never jumps.
    /// </summary>
    internal void SetDimension(TagOrganizerDimension dimension) => Dimension = dimension;

    internal TagOrganizerDimension CycleDimension(int delta)
    {
        Dimension = TagOrganizerTaxonomy.Cycle(Dimension, delta);
        return Dimension;
    }

    internal void SetMode(TagOrganizerMode mode) => Mode = mode;

    internal TagOrganizerEscapeAction HandleEscape()
    {
        if (!IsActive) return TagOrganizerEscapeAction.None;
        if (Mode == TagOrganizerMode.Brush)
        {
            Mode = TagOrganizerMode.MultiSelect;
            return TagOrganizerEscapeAction.ExitBrushToMultiSelect;
        }
        Exit();
        return TagOrganizerEscapeAction.ExitOrganizer;
    }

    internal IReadOnlyList<TagOrganizerValue> GetRecentValues(TagOrganizerDimension dimension) =>
        _recents.TryGetValue(dimension, out var list) ? list : [];

    internal void AddRecent(TagOrganizerDimension dimension, TagOrganizerValue value)
    {
        if (value.IsCreateNew || value.IsRestoreRating) return;
        if (!_recents.TryGetValue(dimension, out var list))
            _recents[dimension] = list = [];
        list.RemoveAll(v => string.Equals(v.Id, value.Id, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, value);
        int cap = TagOrganizerTaxonomy.MaxRecentCount(dimension);
        if (list.Count > cap)
            list.RemoveRange(cap, list.Count - cap);
    }

    internal void RecordModified(string? key, bool stillMatchesFilter, string? newValueLabel, bool wasRemoved = false, TagOrganizerDimension? dimension = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _modifiedKeys.Add(key);
        if (stillMatchesFilter)
            _pendingRemoval.Remove(key);
        else
            _pendingRemoval[key] = new PendingRemovalEntry(newValueLabel ?? "", wasRemoved, dimension ?? Dimension);
    }

    internal void SyncPendingRemoval(string? key, bool stillMatchesFilter, string? newValueLabel, bool? wasRemoved = null, TagOrganizerDimension? dimension = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (stillMatchesFilter)
        {
            _pendingRemoval.Remove(key);
            return;
        }
        var activeDim = dimension ?? Dimension;
        if (_pendingRemoval.TryGetValue(key, out var existing) && existing.Dimension != activeDim)
            return;
        bool resolvedWasRemoved = wasRemoved ?? existing.WasRemoved;
        _pendingRemoval[key] = new PendingRemovalEntry(newValueLabel ?? "", resolvedWasRemoved, activeDim);
    }

    internal void ClearPendingRemovals() => _pendingRemoval.Clear();

    internal bool IsModified(string? key) =>
        !string.IsNullOrWhiteSpace(key) && _modifiedKeys.Contains(key);

    internal bool IsPendingRemoval(string? key, out string? newValueLabel) =>
        IsPendingRemoval(key, out newValueLabel, out _);

    internal bool IsPendingRemoval(string? key, out string? newValueLabel, out bool wasRemoved)
    {
        if (!string.IsNullOrWhiteSpace(key) && _pendingRemoval.TryGetValue(key, out var entry))
        {
            newValueLabel = entry.Label;
            wasRemoved = entry.WasRemoved;
            return true;
        }
        newValueLabel = null;
        wasRemoved = false;
        return false;
    }

    internal static TagOrganizerChipTriState ComputeTriState(int matchCount, int totalCount)
    {
        if (totalCount <= 0 || matchCount <= 0) return TagOrganizerChipTriState.None;
        return matchCount >= totalCount ? TagOrganizerChipTriState.All : TagOrganizerChipTriState.Some;
    }

    /// <summary>
    /// Gmail-style tri-state rule: remove when every selected item has the tag, otherwise add.
    /// </summary>
    internal static bool ShouldAddOnClick(TagOrganizerChipTriState state) =>
        state != TagOrganizerChipTriState.All;

    internal static string TriStatePrefix(TagOrganizerChipTriState state) => state switch
    {
        TagOrganizerChipTriState.All => "✓ ",
        TagOrganizerChipTriState.Some => "– ",
        _ => ""
    };

    internal static TagOrganizerValue? ResolveShortcutValue(int digit1To9, IReadOnlyList<TagOrganizerValue> orderedValues)
    {
        if (digit1To9 < 1 || digit1To9 > 9) return null;
        int index = digit1To9 - 1;
        return index < orderedValues.Count ? orderedValues[index] : null;
    }

    internal static string FormatDimensionMeta(TagOrganizerDimension dimension, IReadOnlyList<string> labels)
    {
        if (labels.Count == 0) return "—";
        if (!TagOrganizerTaxonomy.IsMultiValue(dimension) || labels.Count == 1)
            return string.IsNullOrWhiteSpace(labels[0]) ? "—" : labels[0];
        if (labels.Count == 2)
            return $"{labels[0]} · {labels[1]}";
        return $"{labels[0]} · {labels[1]} +{labels.Count - 2}";
    }

    internal static string FormatBrushHoverMeta(string targetLabel) => $"→ {targetLabel}";

    internal static string FormatPendingRemovalMeta(string valueLabel, bool wasRemoved = false) =>
        wasRemoved
            ? UiText.Format($"已移除 {valueLabel} · 稍后移出")
            : UiText.Format($"已改为 {valueLabel} · 稍后移出");

    internal static string FormatStatusText(
        TagOrganizerMode mode,
        int selectedWallpaperCount,
        int expandedCount,
        TagOrganizerValue? brushTarget)
    {
        if (mode == TagOrganizerMode.Brush)
        {
            return brushTarget is { } target
                ? UiText.Format($"画笔：{target.Label}")
                : UiText.Get("画笔：未选值");
        }
        return selectedWallpaperCount == expandedCount || expandedCount == 0
            ? UiText.Format($"已选 {selectedWallpaperCount:N0} 张")
            : UiText.Format($"已选 {expandedCount:N0} 张");
    }

    internal static string FormatActionToast(int count, int folderCount, string valueLabel, bool added = true)
    {
        if (folderCount > 0)
        {
            return added
                ? UiText.Format($"已为 {count:N0} 张（含 {folderCount:N0} 个文件夹）设置 {valueLabel}")
                : UiText.Format($"已从 {count:N0} 张（含 {folderCount:N0} 个文件夹）移除 {valueLabel}");
        }
        return added
            ? UiText.Format($"已为 {count:N0} 张壁纸设置 {valueLabel}")
            : UiText.Format($"已从 {count:N0} 张壁纸移除 {valueLabel}");
    }

    internal static string FormatFolderBrushConfirm(string folderName, int wallpaperCount, string valueLabel) =>
        UiText.Format($"将为「{folderName}」内 {wallpaperCount:N0} 张壁纸设置 {valueLabel}");

    internal static string FormatMatureDowngradePrompt(int matureCount) =>
        UiText.Format($"其中 {matureCount:N0} 张创意工坊原标为 Mature，将用你的分级覆盖。");

    internal static string FormatRefreshLinkText(int pendingCount) =>
        UiText.Format($"刷新列表（{pendingCount:N0}）");

    /// <summary>
    /// Computes an OKLCH-clamped readable accent color aligned with #343 / FolderChromeReadabilityMath
    /// (L 0.86-0.93 on dark surfaces, L 0.38-0.50 on light surfaces).
    /// </summary>
    internal static RgbColor ComputeReadableAccent(RgbColor baseAccent, bool isLightSurface)
    {
        var decision = FolderChromeReadabilityMath.Evaluate(
            baseAccent,
            new RegionVisualStats(isLightSurface ? 0.92 : 0.14, 0.08, isLightSurface ? 0.93 : 0.20),
            isLightSurface);
        return decision.AccentColor;
    }
}
