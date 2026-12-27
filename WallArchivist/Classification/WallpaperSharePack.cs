using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record SharedWallpaperEntry(
    string WorkshopId,
    string Title,
    string? CustomDisplayName,
    string? Type,
    string Rating,
    long SizeBytes,
    string[]? WorkIds,
    CharacterReference[]? Characters,
    string[]? SceneryIds,
    string[]? CustomTags,
    bool? ReplaceTitleMatches)
{
    public ulong NumericId =>
        ulong.TryParse(WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;
}

internal sealed record SharePackWorkGroup(
    string WorkId,
    string WorkName,
    int TotalCount,
    int InstalledCount,
    long TotalBytes,
    ulong[] WorkshopIds,
    string[] SampleTitles);

internal sealed record WallpaperSharePack(
    string Format,
    int Version,
    string Title,
    string? Note,
    DateTimeOffset CreatedAt,
    SharedWallpaperEntry[] Items,
    ClassificationRules? Rules,
    WallpaperSetImport? WallpaperSet)
{
    public const string CurrentFormat = "wallarchivist-share-pack-v1";
    public const int CurrentVersion = 1;
    public const int MaxSharePackBytes = 16 * 1024 * 1024;
    private const int MaxSetDepth = 16;
    private const int MaxSetNodes = 50_000;
    private const int MaxTitleLength = 256;
    private const int MaxNoteLength = 2000;
    private const int MaxTagLength = 64;
    private const int MaxTagsPerItem = 32;
    private const int MaxFolderNameLength = 128;

    private static readonly Regex CodeFencePattern = new(
        @"```(?:json|jsonc)?\s*(\{[\s\S]*?\})\s*```",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    internal static string SanitizeText(string? value, int maxLength, bool allowNewLines = false)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char c in value)
        {
            // Strip C0/C1 control chars (except optional \n) and Unicode BiDi override/isolate controls
            if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c is '\u200E' or '\u200F')
                continue;
            if (char.IsControl(c))
            {
                if (allowNewLines && c == '\n') sb.Append('\n');
                else if (c == '\t') sb.Append(' ');
                continue;
            }
            sb.Append(c);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static bool LooksLikeSharePack(string? rawText) =>
        !string.IsNullOrWhiteSpace(rawText)
        && rawText.Contains(CurrentFormat, StringComparison.OrdinalIgnoreCase);

    public static ArchiveRating ParseArchiveRating(string? code) =>
        WallpaperContentRatings.ParseArchiveRatingAlias(code) ?? ArchiveRating.Unknown;

    public static string RatingToCode(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Safe => "Everyone",
        ArchiveRating.Mild => "Questionable",
        ArchiveRating.Nsfw => "Nsfw",
        ArchiveRating.Adult => "Mature",
        _ => "Unknown"
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static WallpaperSharePack Parse(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            throw new InvalidDataException(UiText.Get("分享包内容为空。"));
        if (Encoding.UTF8.GetByteCount(rawText) > MaxSharePackBytes)
            throw new InvalidDataException(UiText.Get("分享包文件不得大于 16 MB。"));

        string payload = ExtractJsonPayload(rawText);
        var pack = JsonSerializer.Deserialize<WallpaperSharePack>(payload, JsonOptions)
            ?? throw new InvalidDataException(UiText.Get("无法解析壁纸分享包 JSON。"));

        if (!string.Equals(pack.Format, CurrentFormat, StringComparison.OrdinalIgnoreCase)
            || pack.Version != CurrentVersion)
            throw new InvalidDataException(UiText.Get("不是受支持的 WallArchivist 壁纸分享包格式。"));

        if (pack.Items is not { Length: > 0 })
            throw new InvalidDataException(UiText.Get("分享包中没有包含任何壁纸条目。"));

        var normalizedItems = new List<SharedWallpaperEntry>(pack.Items.Length);
        var seen = new HashSet<ulong>();
        foreach (var entry in pack.Items)
        {
            if (entry is null) continue;
            string rawId = (entry.WorkshopId ?? "").Trim();
            if (rawId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                rawId = rawId["workshop:".Length..].Trim();
            if (!ulong.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong numId) || numId == 0)
                continue;
            if (!seen.Add(numId)) continue;

            string wid = numId.ToString(CultureInfo.InvariantCulture);
            string title = SanitizeText(entry.Title, MaxTitleLength);
            if (title.Length == 0) title = wid;
            string customNameRaw = SanitizeText(entry.CustomDisplayName, MaxTitleLength);
            string? customName = customNameRaw.Length == 0 ? null : customNameRaw;
            string ratingCode = RatingToCode(ParseArchiveRating(entry.Rating));
            string[] cleanWorkIds = (entry.WorkIds ?? [])
                .Select(id => SanitizeText(id, MaxTagLength))
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            CharacterReference[] cleanCharacters = (entry.Characters ?? [])
                .Where(c => c is not null)
                .Select(c => new CharacterReference(
                    SanitizeText(c.WorkId, MaxTagLength),
                    SanitizeText(c.CharacterId, MaxTagLength)))
                .Where(c => c.WorkId.Length > 0 && c.CharacterId.Length > 0)
                .Distinct()
                .ToArray();
            string[] cleanSceneryIds = (entry.SceneryIds ?? [])
                .Select(id => SanitizeText(id, MaxTagLength))
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            string[] cleanCustomTags = (entry.CustomTags ?? [])
                .Select(t => SanitizeText(t, MaxTagLength))
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxTagsPerItem)
                .ToArray();
            normalizedItems.Add(entry with
            {
                WorkshopId = wid,
                Title = title,
                CustomDisplayName = customName,
                Rating = ratingCode,
                SizeBytes = Math.Max(0L, entry.SizeBytes),
                WorkIds = cleanWorkIds,
                Characters = cleanCharacters,
                SceneryIds = cleanSceneryIds,
                CustomTags = cleanCustomTags
            });
        }

        if (normalizedItems.Count == 0)
            throw new InvalidDataException(UiText.Get("分享包中没有有效的 Steam 工坊壁纸 ID。"));

        ClassificationRules? cleanRules = null;
        if (pack.Rules is not null)
        {
            var rawRules = pack.Rules with { Version = ClassificationRules.CurrentVersion, Items = null };
            cleanRules = new ClassificationRules(ClassificationRules.CurrentVersion, null, null, null)
                .MergeWithPatch(rawRules.ToJson()).Rules with { Items = null };
        }

        WallpaperSetImport? cleanSet = null;
        if (pack.WallpaperSet is not null)
        {
            int nodes = 0;
            cleanSet = SanitizeAndValidateSetTree(pack.WallpaperSet, 0, ref nodes);
        }

        string cleanTitle = SanitizeText(pack.Title, MaxTitleLength);
        if (cleanTitle.Length == 0) cleanTitle = UiText.Get("壁纸分享包");
        string cleanNoteRaw = SanitizeText(pack.Note, MaxNoteLength, allowNewLines: true);
        string? cleanNote = cleanNoteRaw.Length == 0 ? null : cleanNoteRaw;
        DateTimeOffset createdAt = pack.CreatedAt == default ? DateTimeOffset.UtcNow : pack.CreatedAt;

        return new WallpaperSharePack(
            CurrentFormat,
            CurrentVersion,
            cleanTitle,
            cleanNote,
            createdAt,
            normalizedItems.ToArray(),
            cleanRules,
            cleanSet);
    }

    public static WallpaperSharePack Create(
        string title,
        string? note,
        IReadOnlyList<WallpaperInfo> wallpapers,
        ClassificationRules baseRules,
        ClassificationIndex? index,
        Func<WallpaperInfo, long> measureBytes,
        bool includeRules,
        bool includeCustomNames,
        WallpaperSetImport? wallpaperSetTree)
    {
        var validWallpapers = wallpapers
            .Select(w => (Wallpaper: w, Id: WorkshopSubscriptions.IdOf(w)))
            .Where(pair => pair.Id != 0)
            .DistinctBy(pair => pair.Id)
            .ToArray();

        if (validWallpapers.Length == 0)
            throw new InvalidOperationException(UiText.Get("当前范围与分级下没有可导出的 Steam 工坊壁纸。"));

        var exportedIdSet = validWallpapers.Select(p => p.Id).ToHashSet();

        ClassificationRules? exportedCatalog = null;
        Dictionary<string, ItemLabels>? normalizedItemLabels = null;

        if (includeRules && index is not null)
        {
            var baseWorksById = (baseRules.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
            var baseSceneryById = (baseRules.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);

            var workMap = new Dictionary<string, WorkRule>(StringComparer.Ordinal);
            var charMapByWork = new Dictionary<string, Dictionary<string, CharacterRule>>(StringComparer.Ordinal);
            var sceneryMap = new Dictionary<string, NameRule>(StringComparer.Ordinal);
            var rawItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);

            foreach (var (wp, numId) in validWallpapers)
            {
                if (string.IsNullOrEmpty(wp.ProjectJsonPath)) continue;
                string wid = numId.ToString(CultureInfo.InvariantCulture);
                var effective = index.GetTags(wp.ProjectJsonPath).ToArray();
                var automatic = index.GetAutomaticTags(wp.ProjectJsonPath).ToArray();
                var effectiveKeys = effective.Select(t => t.Key).ToHashSet();

                bool replaceTitle = automatic.Any(t =>
                    t.Key.Kind is FacetKind.Work or FacetKind.Character
                    && t.Key.Id.Length > 0
                    && !effectiveKeys.Contains(t.Key));

                var itemWorkIds = new List<string>();
                var itemWorkSeen = new HashSet<string>(StringComparer.Ordinal);
                var itemChars = new List<CharacterReference>();
                var itemSceneryIds = new List<string>();
                var itemCustomTags = new List<string>();

                foreach (var tag in effective)
                {
                    if (tag.Key.Id.Length == 0) continue;
                    switch (tag.Key.Kind)
                    {
                        case FacetKind.Work:
                        {
                            string wId = tag.Key.Id;
                            EnsureWorkRule(wId, tag.Name, baseWorksById, workMap, charMapByWork);
                            if (itemWorkSeen.Add(wId)) itemWorkIds.Add(wId);
                            break;
                        }
                        case FacetKind.Character:
                        {
                            int slash = tag.Key.Id.IndexOf('/');
                            if (slash <= 0 || slash >= tag.Key.Id.Length - 1) break;
                            string wId = tag.Key.Id[..slash];
                            string cId = tag.Key.Id[(slash + 1)..];
                            string tagName = tag.Name ?? "";
                            string workFallbackName = tagName.Contains('›') ? tagName.Split('›')[0].Trim() : wId;
                            string charFallbackName = !string.IsNullOrWhiteSpace(tag.NameInWork)
                                ? tag.NameInWork.Trim()
                                : (tagName.Contains('›') ? tagName.Split('›')[^1].Trim() : tagName.Trim());
                            EnsureWorkRule(wId, workFallbackName, baseWorksById, workMap, charMapByWork);
                            EnsureCharRule(wId, cId, charFallbackName, baseWorksById, charMapByWork);
                            if (itemWorkSeen.Add(wId)) itemWorkIds.Add(wId);
                            itemChars.Add(new CharacterReference(wId, cId));
                            break;
                        }
                        case FacetKind.Scenery:
                        {
                            string sId = tag.Key.Id;
                            if (!sceneryMap.ContainsKey(sId))
                            {
                                sceneryMap[sId] = baseSceneryById.TryGetValue(sId, out var existing)
                                    ? existing
                                    : new NameRule(sId, string.IsNullOrWhiteSpace(tag.Name) ? sId : tag.Name.Trim(), null);
                            }
                            if (!itemSceneryIds.Contains(sId, StringComparer.Ordinal))
                                itemSceneryIds.Add(sId);
                            break;
                        }
                        case FacetKind.Custom:
                        {
                            string ct = (tag.Name ?? "").Trim();
                            if (ct.Length > 0 && !itemCustomTags.Contains(ct, StringComparer.OrdinalIgnoreCase))
                                itemCustomTags.Add(ct);
                            break;
                        }
                    }
                }

                if (itemWorkIds.Count > 0 || itemChars.Count > 0 || itemSceneryIds.Count > 0
                    || itemCustomTags.Count > 0 || replaceTitle)
                {
                    rawItems[wid] = new ItemLabels(
                        itemWorkIds.Count > 0 ? itemWorkIds.ToArray() : null,
                        itemChars.Count > 0 ? itemChars.ToArray() : null,
                        itemSceneryIds.Count > 0 ? itemSceneryIds.ToArray() : null,
                        itemCustomTags.Count > 0 ? itemCustomTags.ToArray() : null,
                        Vision: null,
                        WorkEvidence: null,
                        ReplaceTitleWorksAndCharacters: replaceTitle ? true : null);
                }
            }

            if (workMap.Count > 0 || sceneryMap.Count > 0 || rawItems.Count > 0)
            {
                var assembledWorks = workMap.Values
                    .Select(w =>
                    {
                        var chars = charMapByWork.TryGetValue(w.Id, out var cmap) && cmap.Count > 0
                            ? cmap.Values.ToArray() : null;
                        return w with { Characters = chars };
                    })
                    .ToArray();
                var rawDelta = new ClassificationRules(
                    ClassificationRules.CurrentVersion,
                    assembledWorks.Length > 0 ? assembledWorks : null,
                    sceneryMap.Count > 0 ? sceneryMap.Values.ToArray() : null,
                    rawItems.Count > 0 ? rawItems : null);

                var normalized = new ClassificationRules(ClassificationRules.CurrentVersion, null, null, null)
                    .MergeWithPatch(rawDelta.ToJson()).Rules;
                normalizedItemLabels = normalized.Items;
                exportedCatalog = normalized with { Items = null };
            }
        }

        var entries = new List<SharedWallpaperEntry>(validWallpapers.Length);
        foreach (var (wp, numId) in validWallpapers)
        {
            string wid = numId.ToString(CultureInfo.InvariantCulture);
            ItemLabels? labels = normalizedItemLabels?.GetValueOrDefault(wid);
            entries.Add(new SharedWallpaperEntry(
                wid,
                string.IsNullOrWhiteSpace(wp.Title) ? wid : wp.Title.Trim(),
                includeCustomNames && !string.IsNullOrWhiteSpace(wp.CustomDisplayName) ? wp.CustomDisplayName.Trim() : null,
                string.IsNullOrWhiteSpace(wp.WallpaperType) ? null : wp.WallpaperType.Trim().ToLowerInvariant(),
                RatingToCode(wp.EffectiveArchiveRating),
                Math.Max(0L, measureBytes(wp)),
                labels?.WorkIds,
                labels?.Characters,
                labels?.SceneryIds,
                labels?.CustomTags,
                labels?.ReplaceTitleWorksAndCharacters == true ? true : null));
        }

        WallpaperSetImport? prunedSet = null;
        if (wallpaperSetTree is not null)
        {
            var allowedKeys = exportedIdSet.Select(id => $"workshop:{id}").ToHashSet(StringComparer.OrdinalIgnoreCase);
            prunedSet = PruneSetTree(wallpaperSetTree, allowedKeys);
        }

        string cleanTitle = string.IsNullOrWhiteSpace(title) ? UiText.Get("壁纸分享包") : title.Trim();
        string? cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        return new WallpaperSharePack(
            CurrentFormat,
            CurrentVersion,
            cleanTitle,
            cleanNote,
            DateTimeOffset.UtcNow,
            entries.ToArray(),
            exportedCatalog,
            prunedSet);
    }

    private static string PrimaryWorkIdOf(SharedWallpaperEntry item) =>
        item.WorkIds?.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))?.Trim() ?? "";

    public SharePackWorkGroup[] SummarizeWorkGroups(IReadOnlySet<ulong> installedIds, WallpaperRatingFilter allowedRatings)
    {
        var workNames = (Rules?.Works ?? []).ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        var filtered = Items.Where(item => item is not null && allowedRatings.Allows(ParseArchiveRating(item.Rating))).ToArray();

        return filtered
            .GroupBy(PrimaryWorkIdOf, StringComparer.Ordinal)
            .Select(group =>
            {
                string wId = group.Key ?? "";
                string wName = wId.Length == 0
                    ? UiText.Get("未归入作品 / 其他")
                    : workNames.GetValueOrDefault(wId, wId);
                var ids = group.Select(i => i.NumericId).Where(id => id != 0).Distinct().ToArray();
                int installed = ids.Count(installedIds.Contains);
                long totalBytes = group.Sum(i => Math.Max(0L, i.SizeBytes));
                string[] samples = group.Select(i => i.Title).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
                return new SharePackWorkGroup(wId, wName, ids.Length, installed, totalBytes, ids, samples);
            })
            .OrderByDescending(g => g.WorkId.Length > 0)
            .ThenByDescending(g => g.TotalCount)
            .ThenBy(g => g.WorkName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public string? BuildRulesPatchJsonForSelection(IReadOnlySet<ulong> selectedIds)
    {
        if (selectedIds.Count == 0) return null;
        var chosen = Items.Where(i => i is not null && selectedIds.Contains(i.NumericId)).ToArray();
        if (chosen.Length == 0) return null;

        var neededWorks = new HashSet<string>(StringComparer.Ordinal);
        var neededChars = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var neededScenery = new HashSet<string>(StringComparer.Ordinal);
        var patchItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);

        foreach (var entry in chosen)
        {
            string[] entryWorkIds = (entry.WorkIds ?? [])
                .Where(wid => !string.IsNullOrWhiteSpace(wid))
                .Select(wid => wid.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            CharacterReference[] entryChars = (entry.Characters ?? [])
                .Where(ch => ch is not null && !string.IsNullOrWhiteSpace(ch.WorkId) && !string.IsNullOrWhiteSpace(ch.CharacterId))
                .Select(ch => new CharacterReference(ch.WorkId.Trim(), ch.CharacterId.Trim()))
                .Distinct()
                .ToArray();
            string[] entrySceneryIds = (entry.SceneryIds ?? [])
                .Where(sid => !string.IsNullOrWhiteSpace(sid))
                .Select(sid => sid.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            string[] entryCustomTags = (entry.CustomTags ?? [])
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (string wid in entryWorkIds) neededWorks.Add(wid);
            foreach (var ch in entryChars)
            {
                neededWorks.Add(ch.WorkId);
                if (!neededChars.TryGetValue(ch.WorkId, out var cset))
                {
                    cset = new HashSet<string>(StringComparer.Ordinal);
                    neededChars[ch.WorkId] = cset;
                }
                cset.Add(ch.CharacterId);
            }
            foreach (string sid in entrySceneryIds) neededScenery.Add(sid);

            bool hasAnyLabel = entryWorkIds.Length > 0
                || entryChars.Length > 0
                || entrySceneryIds.Length > 0
                || entryCustomTags.Length > 0
                || entry.ReplaceTitleMatches == true;
            if (hasAnyLabel)
            {
                patchItems[entry.WorkshopId] = new ItemLabels(
                    entryWorkIds.Length > 0 ? entryWorkIds : null,
                    entryChars.Length > 0 ? entryChars : null,
                    entrySceneryIds.Length > 0 ? entrySceneryIds : null,
                    entryCustomTags.Length > 0 ? entryCustomTags : null,
                    Vision: null,
                    WorkEvidence: null,
                    ReplaceTitleWorksAndCharacters: entry.ReplaceTitleMatches == true ? true : null);
            }
        }

        var prunedWorks = (Rules?.Works ?? [])
            .Where(w => neededWorks.Contains(w.Id))
            .Select(w =>
            {
                CharacterRule[]? chars = null;
                if (neededChars.TryGetValue(w.Id, out var cset) && w.Characters is { Length: > 0 })
                {
                    var picked = w.Characters.Where(c => cset.Contains(c.Id)).ToArray();
                    if (picked.Length > 0) chars = picked;
                }
                return w with { Characters = chars };
            })
            .ToArray();

        var prunedScenery = (Rules?.Scenery ?? [])
            .Where(s => neededScenery.Contains(s.Id))
            .ToArray();

        if (prunedWorks.Length == 0 && prunedScenery.Length == 0 && patchItems.Count == 0)
            return null;

        var patch = new ClassificationRules(
            ClassificationRules.CurrentVersion,
            prunedWorks.Length > 0 ? prunedWorks : null,
            prunedScenery.Length > 0 ? prunedScenery : null,
            patchItems.Count > 0 ? patchItems : null);
        return patch.ToJson();
    }

    public WallpaperSetImport? BuildWallpaperSetForSelection(IReadOnlySet<ulong> selectedIds, string setName)
    {
        if (selectedIds.Count == 0) return null;
        string rootName = string.IsNullOrWhiteSpace(setName) ? Title : setName.Trim();
        var allowedKeys = selectedIds.Select(id => $"workshop:{id}").ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (WallpaperSet is not null)
        {
            var pruned = PruneSetTree(WallpaperSet, allowedKeys);
            if (pruned is not null)
            {
                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectKeys(pruned, present);
                var missing = Items
                    .Where(i => selectedIds.Contains(i.NumericId) && !present.Contains($"workshop:{i.WorkshopId}"))
                    .Select(i => new WallpaperSetItem($"workshop:{i.WorkshopId}", i.CustomDisplayName ?? i.Title))
                    .ToArray();
                var rootItems = missing.Length > 0 ? pruned.Wallpapers.Concat(missing).ToArray() : pruned.Wallpapers;
                return new WallpaperSetImport(rootName, rootItems, pruned.Children);
            }
        }

        // Auto-build Work subfolders for 2+ item works and root items for singles/unclassified
        var workNames = (Rules?.Works ?? []).ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        var chosen = Items.Where(i => selectedIds.Contains(i.NumericId)).ToArray();
        var direct = new List<WallpaperSetItem>();
        var children = new List<WallpaperSetImport>();

        foreach (var group in chosen.GroupBy(PrimaryWorkIdOf, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var setItems = group
                .Select(i => new WallpaperSetItem($"workshop:{i.WorkshopId}", i.CustomDisplayName ?? i.Title))
                .DistinctBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (group.Key.Length > 0 && setItems.Length >= 2)
            {
                string folderName = workNames.GetValueOrDefault(group.Key, group.Key);
                children.Add(new WallpaperSetImport(folderName, setItems, []));
            }
            else
            {
                direct.AddRange(setItems);
            }
        }

        return new WallpaperSetImport(
            rootName,
            direct.DistinctBy(i => i.Key, StringComparer.OrdinalIgnoreCase).ToArray(),
            children.ToArray());
    }

    public string BuildReadableLinkListText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {Title}");
        if (!string.IsNullOrWhiteSpace(Note))
            sb.AppendLine(Note);
        long totalBytes = Items.Sum(i => Math.Max(0L, i.SizeBytes));
        string sizeStr = totalBytes > 0 ? WallpaperDiskSize.FormatCompact(totalBytes) : UiText.Get("大小未知");
        int count = Items.Length;
        sb.AppendLine(UiText.Format($"共 {count:N0} 张壁纸 · 预计总大小 {sizeStr}"));
        sb.AppendLine();

        var workNames = (Rules?.Works ?? []).ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);
        foreach (var group in Items
            .Where(i => i is not null)
            .GroupBy(PrimaryWorkIdOf, StringComparer.Ordinal)
            .OrderByDescending(g => g.Key.Length > 0)
            .ThenByDescending(g => g.Count()))
        {
            string header = group.Key.Length == 0
                ? UiText.Get("未归入作品 / 其他")
                : workNames.GetValueOrDefault(group.Key, group.Key);
            sb.AppendLine($"## {header} ({group.Count()})");
            foreach (var item in group)
            {
                string meta = item.SizeBytes > 0 ? $" [{WallpaperDiskSize.FormatCompact(item.SizeBytes)}]" : "";
                sb.AppendLine($"- {item.Title}{meta}  https://steamcommunity.com/sharedfiles/filedetails/?id={item.WorkshopId}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void EnsureWorkRule(
        string workId,
        string? fallbackName,
        Dictionary<string, WorkRule> baseWorksById,
        Dictionary<string, WorkRule> workMap,
        Dictionary<string, Dictionary<string, CharacterRule>> charMapByWork)
    {
        if (!workMap.ContainsKey(workId))
        {
            workMap[workId] = baseWorksById.TryGetValue(workId, out var existing)
                ? existing with { Characters = null }
                : new WorkRule(workId, string.IsNullOrWhiteSpace(fallbackName) ? workId : fallbackName.Trim(), null, null);
        }
        if (!charMapByWork.ContainsKey(workId))
            charMapByWork[workId] = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
    }

    private static void EnsureCharRule(
        string workId,
        string charId,
        string fallbackName,
        Dictionary<string, WorkRule> baseWorksById,
        Dictionary<string, Dictionary<string, CharacterRule>> charMapByWork)
    {
        var cmap = charMapByWork[workId];
        if (cmap.ContainsKey(charId)) return;
        CharacterRule? existing = baseWorksById.TryGetValue(workId, out var work)
            ? work.Characters?.FirstOrDefault(c => string.Equals(c.Id, charId, StringComparison.Ordinal))
            : null;
        cmap[charId] = existing ?? new CharacterRule(
            charId,
            string.IsNullOrWhiteSpace(fallbackName) ? charId : fallbackName.Trim(),
            null,
            RequiresWork: true,
            MatchWholeWords: false,
            MatchTitle: false);
    }

    private static WallpaperSetImport? PruneSetTree(WallpaperSetImport node, HashSet<string> allowedKeys)
    {
        var keptWallpapers = (node.Wallpapers ?? [])
            .Where(w => w is not null && !string.IsNullOrWhiteSpace(w.Key) && allowedKeys.Contains(w.Key))
            .DistinctBy(w => w.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var keptChildren = (node.Children ?? [])
            .Where(child => child is not null)
            .Select(child => PruneSetTree(child, allowedKeys))
            .OfType<WallpaperSetImport>()
            .ToArray();
        if (keptWallpapers.Length == 0 && keptChildren.Length == 0)
            return null;
        return new WallpaperSetImport(node.Name, keptWallpapers, keptChildren);
    }

    private static void CollectKeys(WallpaperSetImport node, HashSet<string> seen)
    {
        foreach (var wp in node.Wallpapers ?? [])
        {
            if (wp is not null && !string.IsNullOrWhiteSpace(wp.Key))
                seen.Add(wp.Key);
        }
        foreach (var child in node.Children ?? [])
        {
            if (child is not null)
                CollectKeys(child, seen);
        }
    }

    private static WallpaperSetImport SanitizeAndValidateSetTree(WallpaperSetImport node, int depth, ref int nodes)
    {
        if (depth > MaxSetDepth || ++nodes > MaxSetNodes)
            throw new InvalidDataException(UiText.Get("分享包中的壁纸集目录层级过深或条目过多。"));
        var rawItems = node.Wallpapers ?? [];
        nodes += rawItems.Length;
        if (nodes > MaxSetNodes)
            throw new InvalidDataException(UiText.Get("分享包中的壁纸集目录层级过深或条目过多。"));

        string cleanName = SanitizeText(node.Name, MaxFolderNameLength)
            .Replace('/', ' ')
            .Replace('\\', ' ')
            .Replace("..", "")
            .Trim();
        if (cleanName.Length == 0)
            cleanName = depth == 0 ? UiText.Get("分享壁纸集") : UiText.Get("子文件夹");

        var cleanItems = rawItems
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Key))
            .Select(item => new WallpaperSetItem(
                SanitizeText(item.Key, MaxTitleLength),
                SanitizeText(item.Title, MaxTitleLength)))
            .Where(item => item.Key.Length > 0)
            .ToArray();

        var cleanChildren = new List<WallpaperSetImport>();
        foreach (var child in node.Children ?? [])
        {
            if (child is not null) cleanChildren.Add(SanitizeAndValidateSetTree(child, depth + 1, ref nodes));
        }
        return new WallpaperSetImport(cleanName, cleanItems, cleanChildren.ToArray());
    }

    private static string ExtractJsonPayload(string raw)
    {
        string trimmed = raw.Trim().TrimStart('\uFEFF');
        try
        {
            var match = CodeFencePattern.Match(trimmed);
            if (match.Success) trimmed = match.Groups[1].Value.Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            // Fall back to direct brace extraction if code-fence regex times out
        }
        if (!trimmed.StartsWith('{'))
        {
            int first = trimmed.IndexOf('{');
            int last = trimmed.LastIndexOf('}');
            if (first >= 0 && last > first) trimmed = trimmed[first..(last + 1)];
        }
        return trimmed;
    }
}
