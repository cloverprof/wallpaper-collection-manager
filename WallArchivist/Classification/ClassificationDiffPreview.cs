using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record WallpaperDiffSample(string Title, string Before, string After);

internal sealed record ClassificationImpactDiff(
    string[] AddedWorks,
    int AddedCharacters,
    string[] AddedScenery,
    int GainedCount,
    int ChangedCount,
    int LostCount,
    WallpaperDiffSample[] Samples,
    int StrippedRatingOverrides = 0)
{
    public bool HasLocalImpact => GainedCount > 0 || ChangedCount > 0 || LostCount > 0;

    public string FormatReadableSummary()
    {
        var lines = new List<string>();
        if (AddedWorks.Length > 0)
        {
            string preview = string.Join("、", AddedWorks.Take(5));
            if (AddedWorks.Length > 5) preview += UiText.Format($" 等 {AddedWorks.Length:N0} 个");
            lines.Add(UiText.Format($"新增作品：{preview}"));
        }
        if (AddedCharacters > 0)
            lines.Add(UiText.Format($"新增角色词条：{AddedCharacters:N0} 个"));
        if (AddedScenery.Length > 0)
        {
            string preview = string.Join("、", AddedScenery.Take(5));
            if (AddedScenery.Length > 5) preview += UiText.Format($" 等 {AddedScenery.Length:N0} 个");
            lines.Add(UiText.Format($"新增景色：{preview}"));
        }

        if (HasLocalImpact)
        {
            lines.Add(UiText.Format($"本库实际影响：新获标签 {GainedCount:N0} 张 · 标签变更 {ChangedCount:N0} 张 · 失去标签 {LostCount:N0} 张"));
            if (Samples.Length > 0)
            {
                lines.Add(UiText.Get("变更示例："));
                foreach (var sample in Samples)
                {
                    string shortTitle = sample.Title.Length > 30 ? sample.Title[..30] + "…" : sample.Title;
                    lines.Add($"• {shortTitle}：{sample.Before} → {sample.After}");
                }
            }
        }
        else
        {
            lines.Add(UiText.Get("本库当前已下载壁纸的分类结果无变化。"));
        }

        if (StrippedRatingOverrides > 0)
        {
            lines.Add(UiText.IsEnglish
                ? $"Note: {StrippedRatingOverrides:N0} rating override(s) in this full rules file are ignored; use incremental merge to review rating suggestions."
                : $"注意：完整规则导入会忽略其中的 {StrippedRatingOverrides:N0} 条分级覆盖；如需应用分级建议请改用「增量合并（推荐）」。");
        }

        return string.Join("\n", lines);
    }
}

internal static class ClassificationDiffPreview
{
    public static ClassificationImpactDiff ComputeImpact(
        IReadOnlyList<ClassificationInput> inputs,
        ClassificationRules currentEffective,
        ClassificationRules nextEffective,
        IReadOnlyDictionary<string, WallpaperTagOverrides>? manualOverrides = null,
        Func<ClassificationInput, string?>? identityOf = null,
        int maxSamples = 6)
    {
        var currentWorkIds = (currentEffective.Works ?? []).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var addedWorks = (nextEffective.Works ?? [])
            .Where(w => !currentWorkIds.Contains(w.Id))
            .Select(w => w.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var currentCharKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in currentEffective.Works ?? [])
            foreach (var c in w.Characters ?? [])
                currentCharKeys.Add($"{w.Id}/{c.Id}");
        int addedChars = 0;
        foreach (var w in nextEffective.Works ?? [])
            foreach (var c in w.Characters ?? [])
                if (!currentCharKeys.Contains($"{w.Id}/{c.Id}")) addedChars++;

        var currentSceneryIds = (currentEffective.Scenery ?? []).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var addedScenery = (nextEffective.Scenery ?? [])
            .Where(s => !currentSceneryIds.Contains(s.Id))
            .Select(s => s.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var beforeIndex = new ClassificationIndex(inputs, currentEffective);
        var afterIndex = new ClassificationIndex(inputs, nextEffective);
        if (manualOverrides is { Count: > 0 } && identityOf is not null)
        {
            foreach (var input in inputs)
            {
                if (identityOf(input) is { Length: > 0 } id && manualOverrides.TryGetValue(id, out var edits))
                {
                    beforeIndex.ApplyTagOverrides(input.Key, edits);
                    afterIndex.ApplyTagOverrides(input.Key, edits);
                }
            }
        }

        int gained = 0, changed = 0, lost = 0;
        var samples = new List<WallpaperDiffSample>(maxSamples);

        foreach (var input in inputs)
        {
            var before = RelevantTags(beforeIndex.GetTags(input.Key));
            var after = RelevantTags(afterIndex.GetTags(input.Key));
            if (before.Keys.SetEquals(after.Keys)) continue;

            bool hadAny = before.Keys.Count > 0;
            bool hasAny = after.Keys.Count > 0;
            if (!hadAny && hasAny) gained++;
            else if (hadAny && !hasAny) lost++;
            else if (before.Keys.IsProperSubsetOf(after.Keys)) gained++;
            else if (after.Keys.IsProperSubsetOf(before.Keys)) lost++;
            else changed++;

            if (samples.Count < maxSamples)
            {
                samples.Add(new WallpaperDiffSample(
                    string.IsNullOrWhiteSpace(input.Title) ? (input.WorkshopId ?? input.Key) : input.Title,
                    FormatTagSet(before.Names),
                    FormatTagSet(after.Names)));
            }
        }

        return new ClassificationImpactDiff(addedWorks, addedChars, addedScenery, gained, changed, lost, samples.ToArray());
    }

    private static (HashSet<FacetKey> Keys, string[] Names) RelevantTags(IEnumerable<ClassificationTag> tags)
    {
        var relevant = tags
            .Where(t => t.Key.Id.Length > 0 && t.Key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery or FacetKind.Custom)
            .OrderBy(t => t.Key.Kind)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();
        return (relevant.Select(t => t.Key).ToHashSet(), relevant.Select(t => t.Name).ToArray());
    }

    private static string FormatTagSet(string[] names) =>
        names.Length == 0 ? UiText.Get("（无标签）") : string.Join(" / ", names.Take(3)) + (names.Length > 3 ? "…" : "");
}
