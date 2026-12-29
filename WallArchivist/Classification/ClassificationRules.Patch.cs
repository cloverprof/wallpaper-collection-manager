using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.Classification;

public sealed record PatchMergeSummary(
    int AddedWorks,
    int UpdatedWorks,
    int AddedCharacters,
    int AddedScenery,
    int UpsertedItems,
    int SkippedGenericAliases = 0,
    int VisualOverrides = 0,
    int RatingOverrides = 0,
    int RejectedCoverDowngrades = 0,
    int PendingRatingReviews = 0)
{
    public bool HasChanges =>
        AddedWorks + UpdatedWorks + AddedCharacters + AddedScenery + UpsertedItems + VisualOverrides + RatingOverrides > 0;
}

public sealed partial record ClassificationRules
{
    private static readonly Regex ValidIdPattern = new(@"\A[a-z0-9][a-z0-9_-]{0,79}\z", RegexOptions.Compiled);
    private static readonly Regex CodeFencePattern = new(@"```(?:json|jsonc)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TrailingNoiseSuffixPattern = new(
        @"(?<=[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]{2,})\s*(?:4k|2k|8k|1080p|1440p|2160p|60fps|120fps|uhd|fhd|hdr|hd|live2d|l2d|ver\.?\s*\d*|v\d+|de|en|jp|cn|kr|tw)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> PoisonWorkAndCharacterAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "4k", "2k", "8k", "1080p", "720p", "60fps", "120fps", "30fps", "hdr", "uhd", "hd",
        "live2d", "l2d", "wallpaper", "wallpapers", "wallpaper engine", "dynamic", "animated",
        "anime", "game", "cg", "mv", "ost", "bgm", "scene", "video", "web",
        "壁纸", "动态", "动态壁纸", "高清", "超清", "竖屏", "横屏", "宽屏", "带鱼屏", "双屏", "音频响应"
    };

    public (ClassificationRules Rules, PatchMergeSummary Summary) MergeWithPatch(string rawText)
    {
        string payload = ExtractJsonPayload(rawText);
        ClassificationRules patch = ParsePatchPayload(payload);
        return MergeWithParsedPatch(patch);
    }

    internal (ClassificationRules Rules, PatchMergeSummary Summary) MergeWithParsedPatch(ClassificationRules patch)
    {

        var works = (Works ?? []).ToList();
        var workIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var workIdByNormalizedName = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < works.Count; i++)
        {
            workIndexById[works[i].Id] = i;
            RegisterUnambiguous(workIdByNormalizedName, works[i].Name, works[i].Id);
            foreach (string alias in works[i].Aliases ?? [])
                RegisterUnambiguous(workIdByNormalizedName, alias, works[i].Id);
        }

        var scenery = (Scenery ?? []).ToList();
        var sceneryIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var sceneryIdByNormalizedName = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < scenery.Count; i++)
        {
            sceneryIndexById[scenery[i].Id] = i;
            RegisterUnambiguous(sceneryIdByNormalizedName, scenery[i].Name, scenery[i].Id);
            foreach (string alias in scenery[i].Aliases ?? [])
                RegisterUnambiguous(sceneryIdByNormalizedName, alias, scenery[i].Id);
        }

        var workIdRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var charIdRemap = new Dictionary<(string WorkId, string RawCharId), string>();
        var sceneryIdRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int addedWorks = 0, updatedWorks = 0, addedCharacters = 0, addedScenery = 0, skippedGenericAliases = 0;

        foreach (var patchWork in patch.Works ?? [])
        {
            if (patchWork is null) continue;
            string rawWorkId = (patchWork.Id ?? "").Trim();
            string patchWorkName = (patchWork.Name ?? "").Trim();
            if (string.IsNullOrEmpty(rawWorkId) && string.IsNullOrEmpty(patchWorkName)) continue;

            string resolvedWorkId = ResolveWorkTargetId(rawWorkId, patchWorkName, workIndexById, workIdByNormalizedName);
            if (!string.IsNullOrEmpty(rawWorkId)) workIdRemap[rawWorkId] = resolvedWorkId;
            if (!string.IsNullOrEmpty(patchWorkName)) workIdRemap[patchWorkName] = resolvedWorkId;

            if (workIndexById.TryGetValue(resolvedWorkId, out int existingIdx))
            {
                var current = works[existingIdx];
                bool workModified = false;

                var extraWorkAliases = FilterSafeAliases(patchWork.Aliases, ref skippedGenericAliases);
                if (!string.IsNullOrEmpty(patchWorkName)
                    && !string.Equals(patchWorkName, current.Name, StringComparison.OrdinalIgnoreCase)
                    && !IsPoisonAlias(patchWorkName))
                    extraWorkAliases.Add(patchWorkName);

                var mergedAliases = MergeAliases(current.Aliases, extraWorkAliases, current.Name);
                if (!SequenceEqualIgnoreCase(current.Aliases, mergedAliases))
                    workModified = true;

                var chars = (current.Characters ?? []).ToList();
                var charIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
                var charIdByName = new Dictionary<string, string?>(StringComparer.Ordinal);
                var charIdByPrimaryName = new Dictionary<string, string?>(StringComparer.Ordinal);
                for (int ci = 0; ci < chars.Count; ci++)
                {
                    charIndexById[chars[ci].Id] = ci;
                    RegisterUnambiguous(charIdByName, chars[ci].Name, chars[ci].Id);
                    RegisterUnambiguous(charIdByPrimaryName, chars[ci].Name, chars[ci].Id);
                    foreach (string a in chars[ci].Aliases ?? [])
                        RegisterUnambiguous(charIdByName, a, chars[ci].Id);
                }

                foreach (var patchChar in patchWork.Characters ?? [])
                {
                    if (patchChar is null) continue;
                    string rawCharId = (patchChar.Id ?? "").Trim();
                    string patchCharName = (patchChar.Name ?? "").Trim();
                    if (string.IsNullOrEmpty(rawCharId) && string.IsNullOrEmpty(patchCharName)) continue;

                    var (resolvedCharId, matchedByNoiseStrip) = ResolveCharacterTargetId(
                        rawCharId, patchCharName, patchChar.Aliases, resolvedWorkId, charIndexById, charIdByName, charIdByPrimaryName);
                    if (!string.IsNullOrEmpty(rawCharId)) charIdRemap[(resolvedWorkId, rawCharId.ToLowerInvariant())] = resolvedCharId;
                    if (!string.IsNullOrEmpty(patchCharName)) charIdRemap[(resolvedWorkId, patchCharName.ToLowerInvariant())] = resolvedCharId;

                    if (charIndexById.TryGetValue(resolvedCharId, out int ci))
                    {
                        var curChar = chars[ci];
                        var extraCharAliases = FilterSafeAliases(patchChar.Aliases, ref skippedGenericAliases);
                        if (!matchedByNoiseStrip
                            && !string.IsNullOrEmpty(patchCharName)
                            && !string.Equals(patchCharName, curChar.Name, StringComparison.OrdinalIgnoreCase)
                            && !IsPoisonAlias(patchCharName))
                            extraCharAliases.Add(patchCharName);
                        var mergedCharAliases = MergeAliases(curChar.Aliases, extraCharAliases, curChar.Name);
                        bool reqWork = curChar.RequiresWork || patchChar.RequiresWork;
                        bool wholeWords = curChar.MatchWholeWords || patchChar.MatchWholeWords;
                        bool? matchTitle = patchChar.MatchTitle ?? curChar.MatchTitle;
                        if (!SequenceEqualIgnoreCase(curChar.Aliases, mergedCharAliases)
                            || reqWork != curChar.RequiresWork
                            || wholeWords != curChar.MatchWholeWords
                            || matchTitle != curChar.MatchTitle)
                        {
                            chars[ci] = curChar with
                            {
                                Aliases = mergedCharAliases,
                                RequiresWork = reqWork,
                                MatchWholeWords = wholeWords,
                                MatchTitle = matchTitle
                            };
                            foreach (string a in mergedCharAliases ?? [])
                                RegisterUnambiguous(charIdByName, a, curChar.Id);
                            workModified = true;
                        }
                    }
                    else
                    {
                        string displayName = !string.IsNullOrEmpty(patchCharName) ? patchCharName : resolvedCharId;
                        var safeCharAliases = FilterSafeAliases(patchChar.Aliases, ref skippedGenericAliases);
                        bool requiresWork = patchChar.RequiresWork
                            || (!patchChar.MatchWholeWords && TextKey.Normalize(displayName).Length == 1);
                        var newChar = new CharacterRule(
                            resolvedCharId,
                            displayName,
                            MergeAliases(null, safeCharAliases, displayName),
                            requiresWork,
                            patchChar.MatchWholeWords,
                            patchChar.MatchTitle);
                        charIndexById[resolvedCharId] = chars.Count;
                        RegisterUnambiguous(charIdByName, newChar.Name, newChar.Id);
                        RegisterUnambiguous(charIdByPrimaryName, newChar.Name, newChar.Id);
                        foreach (string a in newChar.Aliases ?? [])
                            RegisterUnambiguous(charIdByName, a, newChar.Id);
                        chars.Add(newChar);
                        addedCharacters++;
                        workModified = true;
                    }
                }

                if (workModified)
                {
                    works[existingIdx] = current with
                    {
                        Aliases = mergedAliases,
                        Characters = chars.Count > 0 ? chars.ToArray() : null
                    };
                    updatedWorks++;
                }
            }
            else
            {
                string displayName = !string.IsNullOrEmpty(patchWorkName) ? patchWorkName : resolvedWorkId;
                var safeWorkAliases = FilterSafeAliases(patchWork.Aliases, ref skippedGenericAliases);
                var newChars = new List<CharacterRule>();
                var seenCharIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var patchChar in patchWork.Characters ?? [])
                {
                    if (patchChar is null) continue;
                    string rawCharId = (patchChar.Id ?? "").Trim();
                    string patchCharName = (patchChar.Name ?? "").Trim();
                    if (string.IsNullOrEmpty(rawCharId) && string.IsNullOrEmpty(patchCharName)) continue;

                    string cSlug = NormalizeNewSlug(!string.IsNullOrEmpty(rawCharId) ? rawCharId : patchCharName, resolvedWorkId);
                    if (!seenCharIds.Add(cSlug)) continue;
                    if (!string.IsNullOrEmpty(rawCharId)) charIdRemap[(resolvedWorkId, rawCharId.ToLowerInvariant())] = cSlug;
                    if (!string.IsNullOrEmpty(patchCharName)) charIdRemap[(resolvedWorkId, patchCharName.ToLowerInvariant())] = cSlug;

                    string cName = !string.IsNullOrEmpty(patchCharName) ? patchCharName : cSlug;
                    var safeCharAliases = FilterSafeAliases(patchChar.Aliases, ref skippedGenericAliases);
                    bool requiresWork = patchChar.RequiresWork
                        || (!patchChar.MatchWholeWords && TextKey.Normalize(cName).Length == 1);
                    newChars.Add(new CharacterRule(
                        cSlug,
                        cName,
                        MergeAliases(null, safeCharAliases, cName),
                        requiresWork,
                        patchChar.MatchWholeWords,
                        patchChar.MatchTitle));
                    addedCharacters++;
                }

                var newWork = new WorkRule(
                    resolvedWorkId,
                    displayName,
                    MergeAliases(null, safeWorkAliases, displayName),
                    newChars.Count > 0 ? newChars.ToArray() : null);
                workIndexById[resolvedWorkId] = works.Count;
                RegisterUnambiguous(workIdByNormalizedName, newWork.Name, newWork.Id);
                foreach (string a in newWork.Aliases ?? [])
                    RegisterUnambiguous(workIdByNormalizedName, a, newWork.Id);
                works.Add(newWork);
                addedWorks++;
            }
        }

        foreach (var patchScenery in patch.Scenery ?? [])
        {
            if (patchScenery is null) continue;
            string rawId = (patchScenery.Id ?? "").Trim();
            string patchName = (patchScenery.Name ?? "").Trim();
            if (string.IsNullOrEmpty(rawId) && string.IsNullOrEmpty(patchName)) continue;

            string resolvedId = ResolveSceneryTargetId(rawId, patchName, sceneryIndexById, sceneryIdByNormalizedName);
            if (!string.IsNullOrEmpty(rawId)) sceneryIdRemap[rawId] = resolvedId;
            if (!string.IsNullOrEmpty(patchName)) sceneryIdRemap[patchName] = resolvedId;

            if (sceneryIndexById.TryGetValue(resolvedId, out int idx))
            {
                var cur = scenery[idx];
                var extra = new List<string>(patchScenery.Aliases ?? []);
                if (!string.IsNullOrEmpty(patchName)
                    && !string.Equals(patchName, cur.Name, StringComparison.OrdinalIgnoreCase))
                    extra.Add(patchName);
                var merged = MergeAliases(cur.Aliases, extra, cur.Name);
                if (!SequenceEqualIgnoreCase(cur.Aliases, merged))
                    scenery[idx] = cur with { Aliases = merged };
            }
            else
            {
                string displayName = !string.IsNullOrEmpty(patchName) ? patchName : resolvedId;
                var added = new NameRule(resolvedId, displayName, MergeAliases(null, patchScenery.Aliases ?? [], displayName));
                sceneryIndexById[resolvedId] = scenery.Count;
                RegisterUnambiguous(sceneryIdByNormalizedName, added.Name, added.Id);
                scenery.Add(added);
                addedScenery++;
            }
        }

        // Build final character lookup maps after all works/characters are merged
        var charsByWork = new Dictionary<string, (HashSet<string> Ids, Dictionary<string, string?> ByName)>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var byName = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var ch in work.Characters ?? [])
            {
                ids.Add(ch.Id);
                RegisterUnambiguous(byName, ch.Name, ch.Id);
                foreach (string a in ch.Aliases ?? [])
                    RegisterUnambiguous(byName, a, ch.Id);
            }
            charsByWork[work.Id] = (ids, byName);
        }

        var items = Items is null
            ? new Dictionary<string, ItemLabels>(StringComparer.Ordinal)
            : new Dictionary<string, ItemLabels>(Items, StringComparer.Ordinal);
        int upsertedItems = 0, visualOverrides = 0, ratingOverrides = 0;

        foreach (var (rawKey, rawLabels) in patch.Items ?? [])
        {
            if (rawLabels is null) continue;
            string itemId = (rawKey ?? "").Trim();
            if (itemId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                itemId = itemId["workshop:".Length..].Trim();
            if (!ulong.TryParse(itemId, out ulong numericId) || numericId == 0)
                throw new InvalidDataException(UiText.Format($"无效的创意工坊项目 ID：{rawKey}"));
            itemId = numericId.ToString();

            var resolvedWorkIds = new List<string>();
            var workIdSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawWid in rawLabels.WorkIds ?? [])
            {
                string wid = ResolveWorkReference(rawWid, workIdRemap, workIndexById, workIdByNormalizedName);
                if (workIdSeen.Add(wid)) resolvedWorkIds.Add(wid);
            }

            var resolvedChars = new List<CharacterReference>();
            foreach (var chRef in rawLabels.Characters ?? [])
            {
                if (chRef is null) continue;
                string wid = ResolveWorkReference(chRef.WorkId ?? "", workIdRemap, workIndexById, workIdByNormalizedName);
                string cid = ResolveCharacterReference(wid, chRef.CharacterId ?? "", charIdRemap, charsByWork);
                string? ev = string.IsNullOrWhiteSpace(chRef.Evidence) ? null : TrimText(chRef.Evidence, 200);
                resolvedChars.Add(new CharacterReference(wid, cid, ev));
            }

            Dictionary<string, string>? resolvedWorkEvidence = null;
            if (rawLabels.WorkEvidence is { Count: > 0 })
            {
                resolvedWorkEvidence = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (rawWid, ev) in rawLabels.WorkEvidence)
                {
                    if (string.IsNullOrWhiteSpace(ev)) continue;
                    string wid = ResolveWorkReference(rawWid, workIdRemap, workIndexById, workIdByNormalizedName);
                    string trimmedEv = TrimText(ev, 200);
                    if (ValidText(trimmedEv))
                    {
                        resolvedWorkEvidence[wid] = trimmedEv;
                        if (workIdSeen.Add(wid)) resolvedWorkIds.Add(wid);
                    }
                }
                if (resolvedWorkEvidence.Count == 0) resolvedWorkEvidence = null;
            }

            var resolvedScenery = new List<string>();
            var scenerySeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawSid in rawLabels.SceneryIds ?? [])
            {
                string sid = ResolveSceneryReference(rawSid, sceneryIdRemap, sceneryIndexById, sceneryIdByNormalizedName);
                if (scenerySeen.Add(sid)) resolvedScenery.Add(sid);
            }

            var resolvedCustom = (rawLabels.CustomTags ?? [])
                .Select(tag => TrimText(tag ?? "", 200))
                .Where(ValidText)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            VisualEvidence? resolvedVision = null;
            if (rawLabels.Vision is { } vis && !string.IsNullOrWhiteSpace(vis.Source))
            {
                string srcText = TrimText(vis.Source, 200);
                if (ValidText(srcText))
                {
                    string? clue = string.IsNullOrWhiteSpace(vis.Clue) ? null : TrimText(vis.Clue, 240);
                    resolvedVision = new VisualEvidence(srcText, clue);
                }
            }

            ItemVisualPatch? resolvedVisual = null;
            if (rawLabels.Visual is { } rawVisual)
            {
                rawVisual.Validate(itemId);
                if (rawVisual.HasAnyDimension || rawVisual.Lock is not null)
                {
                    resolvedVisual = rawVisual.Normalize();
                    visualOverrides++;
                }
            }

            rawLabels.ValidateRating(itemId);
            string? resolvedRating = rawLabels.Rating;
            string? resolvedRatingBasis = resolvedRating is not null
                ? (rawLabels.RatingBasis ?? "cover")
                : null;
            if (resolvedRating is not null)
                ratingOverrides++;

            var normalizedPatch = new ItemLabels(
                resolvedWorkIds.Count > 0 ? resolvedWorkIds.ToArray() : null,
                resolvedChars.Count > 0 ? DeduplicateCharacterRefs(resolvedChars) : null,
                resolvedScenery.Count > 0 ? resolvedScenery.ToArray() : null,
                resolvedCustom.Length > 0 ? resolvedCustom : null,
                resolvedVision,
                resolvedWorkEvidence,
                rawLabels.ReplaceTitleWorksAndCharacters,
                resolvedVisual,
                resolvedRating,
                resolvedRatingBasis);

            if (!normalizedPatch.HasSemanticContent && resolvedVisual is null && resolvedRating is null)
                continue;

            if (items.TryGetValue(itemId, out var prev) && normalizedPatch.ReplaceTitleWorksAndCharacters != true)
            {
                items[itemId] = MergeItemLabels(prev, normalizedPatch);
            }
            else
            {
                items[itemId] = normalizedPatch;
            }
            if (normalizedPatch.HasSemanticContent)
                upsertedItems++;
        }

        var mergedRules = new ClassificationRules(
            CurrentVersion,
            works.Count > 0 ? works.ToArray() : null,
            scenery.Count > 0 ? scenery.ToArray() : null,
            items.Count > 0 ? items : null);

        var validated = Parse(mergedRules.ToJson());
        return (validated, new PatchMergeSummary(addedWorks, updatedWorks, addedCharacters, addedScenery, upsertedItems, skippedGenericAliases, visualOverrides, ratingOverrides));
    }

    internal static bool IsPoisonAlias(string? candidate)
    {
        string norm = TextKey.Normalize(candidate);
        if (norm.Length == 0) return false;
        if (norm.Length == 1 && char.IsAsciiLetterOrDigit(norm[0])) return true;
        return PoisonWorkAndCharacterAliases.Contains(norm);
    }

    internal static List<string> FilterSafeAliases(IEnumerable<string>? candidates, ref int skippedGenericAliases)
    {
        var result = new List<string>();
        if (candidates is null) return result;
        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (IsPoisonAlias(raw))
            {
                skippedGenericAliases++;
                continue;
            }
            result.Add(raw);
        }
        return result;
    }

    internal static string ExtractJsonPayload(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidDataException(UiText.Get("内容为空，未检测到有效的规则 JSON。"));

        string trimmed = raw.Trim().TrimStart('\uFEFF');
        var fenceMatch = CodeFencePattern.Match(trimmed);
        if (fenceMatch.Success)
            trimmed = fenceMatch.Groups[1].Value.Trim();

        if (!trimmed.StartsWith('{'))
        {
            int first = trimmed.IndexOf('{');
            int last = trimmed.LastIndexOf('}');
            if (first >= 0 && last > first)
                trimmed = trimmed[first..(last + 1)];
        }
        return trimmed;
    }

    internal static ClassificationRules ParsePatchPayload(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(UiText.Get("规则 JSON 根节点必须是对象。"));

        JsonElement target = doc.RootElement;
        if (HasPropertyIgnoreCase(target, "entries") || HasPropertyIgnoreCase(target, "ruleCatalog"))
            throw new InvalidDataException(UiText.Get("这是给 AI 的输入文件。请导入 AI 返回的增量 JSON。"));
        bool hasRuleSections = HasPropertyIgnoreCase(target, "works")
            || HasPropertyIgnoreCase(target, "scenery")
            || HasPropertyIgnoreCase(target, "items");
        if (!hasRuleSections && TryGetPropertyIgnoreCase(target, "rules", out var unwrapped) && unwrapped.ValueKind == JsonValueKind.Object)
            target = unwrapped;

        if (TryGetPropertyIgnoreCase(target, "version", out var verProp)
            && (verProp.ValueKind != JsonValueKind.Number || !verProp.TryGetInt32(out int v) || v != CurrentVersion))
            throw new InvalidDataException(UiText.Get("规则文件的 version 必须为 1。"));

        RejectRemovedVisualFields(target);

        var parsed = target.Deserialize(ClassificationJsonContext.WebIndented.ClassificationRules)
            ?? throw new InvalidDataException(UiText.Get("无法解析规则 JSON。"));
        return parsed with { Version = CurrentVersion };
    }

    private static bool HasPropertyIgnoreCase(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out _);

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static void RegisterUnambiguous(Dictionary<string, string?> map, string? label, string id)
    {
        if (string.IsNullOrWhiteSpace(label)) return;
        string norm = TextKey.Normalize(label);
        if (norm.Length == 0) return;
        if (!map.TryGetValue(norm, out string? existing))
            map[norm] = id;
        else if (existing is not null && !string.Equals(existing, id, StringComparison.Ordinal))
            map[norm] = null;
    }

    private static string ResolveWorkTargetId(string rawId, string name,
        Dictionary<string, int> byId, Dictionary<string, string?> byNormName)
    {
        if (!string.IsNullOrEmpty(rawId) && byId.ContainsKey(rawId)) return rawId;
        string slug = TryNormalizeSlug(rawId, null);
        if (slug.Length > 0 && byId.ContainsKey(slug)) return slug;
        if (!string.IsNullOrEmpty(rawId) && byNormName.TryGetValue(TextKey.Normalize(rawId), out var fromRaw) && fromRaw is not null)
            return fromRaw;
        if (!string.IsNullOrEmpty(name) && byNormName.TryGetValue(TextKey.Normalize(name), out var fromName) && fromName is not null)
            return fromName;
        return NormalizeNewSlug(!string.IsNullOrEmpty(rawId) ? rawId : name, null);
    }

    private static (string CharId, bool MatchedByNoiseStrip) ResolveCharacterTargetId(string rawId, string name, string[]? patchAliases, string workId,
        Dictionary<string, int> byId, Dictionary<string, string?> byNormName, Dictionary<string, string?> byPrimaryName)
    {
        string stripped = StripWorkPrefix(rawId, workId);
        if (stripped.Length > 0 && byId.ContainsKey(stripped)) return (stripped, false);
        string slug = TryNormalizeSlug(stripped, workId);
        if (slug.Length > 0 && byId.ContainsKey(slug)) return (slug, false);
        if (stripped.Length > 0 && byNormName.TryGetValue(TextKey.Normalize(stripped), out var fromRaw) && fromRaw is not null)
            return (fromRaw, false);
        if (!string.IsNullOrEmpty(name) && byNormName.TryGetValue(TextKey.Normalize(name), out var fromName) && fromName is not null)
            return (fromName, false);
        // Collapse trailing format/region noise suffixes (e.g. "约克DE", "约克4K", "约克 Live2D")
        // into an existing unambiguous CJK primary character name without polluting its aliases.
        foreach (string candidate in new[] { name, stripped })
        {
            if (TryStripTrailingNoiseSuffix(candidate, out string cleaned)
                && byPrimaryName.TryGetValue(TextKey.Normalize(cleaned), out var fromNoise)
                && fromNoise is not null)
                return (fromNoise, true);
        }
        if (patchAliases is { Length: > 0 })
        {
            string? matchedByAlias = null;
            bool ambiguous = false;
            foreach (string alias in patchAliases)
            {
                if (IsPoisonAlias(alias)) continue;
                string normAlias = TextKey.Normalize(alias);
                if (normAlias.Length == 0) continue;
                if (byPrimaryName.TryGetValue(normAlias, out var existingId) && existingId is not null)
                {
                    if (matchedByAlias is null) matchedByAlias = existingId;
                    else if (!string.Equals(matchedByAlias, existingId, StringComparison.Ordinal))
                    {
                        ambiguous = true;
                        break;
                    }
                }
            }
            if (!ambiguous && matchedByAlias is not null)
                return (matchedByAlias, false);
        }
        return (NormalizeNewSlug(stripped.Length > 0 ? stripped : name, workId), false);
    }

    internal static bool TryStripTrailingNoiseSuffix(string? raw, out string cleaned)
    {
        cleaned = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        var match = TrailingNoiseSuffixPattern.Match(trimmed);
        if (!match.Success || match.Index < 2) return false;
        string basePart = trimmed[..match.Index].TrimEnd(' ', '-', '_', '·', '・', '(', '（');
        if (basePart.Length < 2) return false;
        cleaned = basePart;
        return true;
    }

    private static string ResolveSceneryTargetId(string rawId, string name,
        Dictionary<string, int> byId, Dictionary<string, string?> byNormName)
    {
        if (!string.IsNullOrEmpty(rawId) && byId.ContainsKey(rawId)) return rawId;
        string slug = TryNormalizeSlug(rawId, null);
        if (slug.Length > 0 && byId.ContainsKey(slug)) return slug;
        if (!string.IsNullOrEmpty(rawId) && byNormName.TryGetValue(TextKey.Normalize(rawId), out var fromRaw) && fromRaw is not null)
            return fromRaw;
        if (!string.IsNullOrEmpty(name) && byNormName.TryGetValue(TextKey.Normalize(name), out var fromName) && fromName is not null)
            return fromName;
        return NormalizeNewSlug(!string.IsNullOrEmpty(rawId) ? rawId : name, null);
    }

    private static string ResolveWorkReference(string raw, Dictionary<string, string> remap,
        Dictionary<string, int> byId, Dictionary<string, string?> byNormName)
    {
        string trimmed = (raw ?? "").Trim();
        if (remap.TryGetValue(trimmed, out var remapped)) return remapped;
        if (byId.ContainsKey(trimmed)) return trimmed;
        string slug = TryNormalizeSlug(trimmed, null);
        if (slug.Length > 0 && byId.ContainsKey(slug)) return slug;
        if (byNormName.TryGetValue(TextKey.Normalize(trimmed), out var byName) && byName is not null)
            return byName;
        return slug.Length > 0 ? slug : trimmed;
    }

    private static string ResolveCharacterReference(string workId, string rawChar,
        Dictionary<(string WorkId, string RawCharId), string> remap,
        Dictionary<string, (HashSet<string> Ids, Dictionary<string, string?> ByName)> charsByWork)
    {
        string trimmed = StripWorkPrefix((rawChar ?? "").Trim(), workId);
        if (remap.TryGetValue((workId, trimmed.ToLowerInvariant()), out var remapped)) return remapped;
        if (remap.TryGetValue((workId, (rawChar ?? "").Trim().ToLowerInvariant()), out remapped)) return remapped;
        if (charsByWork.TryGetValue(workId, out var lookup))
        {
            if (lookup.Ids.Contains(trimmed)) return trimmed;
            string slug = TryNormalizeSlug(trimmed, workId);
            if (slug.Length > 0 && lookup.Ids.Contains(slug)) return slug;
            if (lookup.ByName.TryGetValue(TextKey.Normalize(trimmed), out var byName) && byName is not null)
                return byName;
            return slug.Length > 0 ? slug : trimmed;
        }
        return trimmed;
    }

    private static string ResolveSceneryReference(string raw, Dictionary<string, string> remap,
        Dictionary<string, int> byId, Dictionary<string, string?> byNormName)
    {
        string trimmed = (raw ?? "").Trim();
        if (remap.TryGetValue(trimmed, out var remapped)) return remapped;
        if (byId.ContainsKey(trimmed)) return trimmed;
        string slug = TryNormalizeSlug(trimmed, null);
        if (slug.Length > 0 && byId.ContainsKey(slug)) return slug;
        if (byNormName.TryGetValue(TextKey.Normalize(trimmed), out var byName) && byName is not null)
            return byName;
        return slug.Length > 0 ? slug : trimmed;
    }

    private static string StripWorkPrefix(string raw, string? workId)
    {
        string trimmed = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return "";
        if (!string.IsNullOrEmpty(workId) && trimmed.StartsWith(workId + "/", StringComparison.OrdinalIgnoreCase))
            return trimmed[(workId.Length + 1)..].Trim();
        int slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..].Trim() : trimmed;
    }

    private static string TryNormalizeSlug(string raw, string? stripWorkPrefix)
    {
        string input = stripWorkPrefix is not null ? StripWorkPrefix(raw, stripWorkPrefix) : (raw ?? "").Trim();
        if (input.Length == 0) return "";
        var sb = new StringBuilder(input.Length);
        bool prevDash = false;
        foreach (char ch in input.ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (ch is '-' or ' ' or '.' or '/' or ':')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
        }
        string slug = sb.ToString().Trim('-', '_');
        if (slug.Length > 80) slug = slug[..80].TrimEnd('-', '_');
        return ValidIdPattern.IsMatch(slug) ? slug : "";
    }

    private static string NormalizeNewSlug(string raw, string? stripWorkPrefix)
    {
        string slug = TryNormalizeSlug(raw, stripWorkPrefix);
        if (slug.Length > 0) return slug;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((raw ?? "").Trim()))).ToLowerInvariant();
        return "r-" + hash[..10];
    }

    private static ItemLabels MergeItemLabels(ItemLabels prev, ItemLabels patch)
    {
        var workIds = (prev.WorkIds ?? []).Concat(patch.WorkIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var chars = DeduplicateCharacterRefs((prev.Characters ?? []).Concat(patch.Characters ?? []));
        var sceneryIds = (prev.SceneryIds ?? []).Concat(patch.SceneryIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var customTags = (prev.CustomTags ?? []).Concat(patch.CustomTags ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        Dictionary<string, string>? workEvidence = null;
        if (prev.WorkEvidence is { Count: > 0 } || patch.WorkEvidence is { Count: > 0 })
        {
            workEvidence = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in prev.WorkEvidence ?? []) workEvidence[k] = v;
            foreach (var (k, v) in patch.WorkEvidence ?? []) workEvidence[k] = v;
        }

        return new ItemLabels(
            workIds.Length > 0 ? workIds : null,
            chars.Length > 0 ? chars : null,
            sceneryIds.Length > 0 ? sceneryIds : null,
            customTags.Length > 0 ? customTags : null,
            patch.Vision ?? prev.Vision,
            workEvidence,
            patch.ReplaceTitleWorksAndCharacters ?? prev.ReplaceTitleWorksAndCharacters,
            MergeVisualPatches(prev.Visual, patch.Visual),
            patch.Rating ?? prev.Rating,
            patch.Rating is not null ? (patch.RatingBasis ?? "cover") : prev.RatingBasis);
    }

    internal static ItemVisualPatch? MergeVisualPatches(ItemVisualPatch? prev, ItemVisualPatch? patch)
    {
        if (patch is null) return prev;
        if (prev is null || (!patch.HasAnyDimension && patch.Lock is not null)) return patch;
        return new ItemVisualPatch(
            patch.StyleScales ?? prev.StyleScales,
            patch.ColorTones ?? prev.ColorTones,
            patch.Brightness ?? prev.Brightness,
            patch.Complexity ?? prev.Complexity,
            patch.Lock ?? prev.Lock);
    }

    internal (ClassificationRules CleanedRules, ItemRatingPatch[] RatingOverrides) ExtractAndStripRatingOverrides()
    {
        if (Items is not { Count: > 0 }) return (this, []);
        List<ItemRatingPatch>? extracted = null;
        Dictionary<string, ItemLabels>? cleanedItems = null;
        foreach (var (itemId, item) in Items)
        {
            if (item.Rating is null && item.RatingBasis is null) continue;
            item.ValidateRating(itemId);
            cleanedItems ??= new Dictionary<string, ItemLabels>(Items, StringComparer.Ordinal);
            if (item.Rating is not null
                && WallpaperContentRatings.TryParsePatchRating(item.Rating, out var rating)
                && WallpaperContentRatings.TryParseRatingBasis(item.RatingBasis, out string basis))
            {
                (extracted ??= new List<ItemRatingPatch>()).Add(new ItemRatingPatch(itemId, rating, basis));
            }
            var stripped = item with { Rating = null, RatingBasis = null };
            if (stripped.HasSemanticContent || stripped.Visual is not null)
                cleanedItems[itemId] = stripped;
            else
                cleanedItems.Remove(itemId);
        }
        if (cleanedItems is null) return (this, []);
        var cleaned = this with { Items = cleanedItems.Count > 0 ? cleanedItems : null };
        return (cleaned, extracted?.ToArray() ?? []);
    }

    internal (ClassificationRules CleanedRules, KeyValuePair<string, ItemVisualPatch>[] VisualOverrides) ExtractAndStripVisualOverrides()
    {
        if (Items is not { Count: > 0 }) return (this, []);
        List<KeyValuePair<string, ItemVisualPatch>>? extracted = null;
        Dictionary<string, ItemLabels>? cleanedItems = null;
        foreach (var (itemId, item) in Items)
        {
            if (item.Visual is not { } visual) continue;
            cleanedItems ??= new Dictionary<string, ItemLabels>(Items, StringComparer.Ordinal);
            if (visual.HasAnyDimension || visual.Lock is not null)
            {
                string key = VisualStyleIndex.KeyOf(itemId, null)!;
                (extracted ??= new List<KeyValuePair<string, ItemVisualPatch>>()).Add(new(key, visual.Normalize()));
            }
            var stripped = item with { Visual = null };
            if (stripped.HasSemanticContent || stripped.HasRatingOverride)
                cleanedItems[itemId] = stripped;
            else
                cleanedItems.Remove(itemId);
        }
        if (cleanedItems is null) return (this, []);
        var cleaned = this with { Items = cleanedItems.Count > 0 ? cleanedItems : null };
        return (cleaned, extracted?.ToArray() ?? []);
    }

    private static CharacterReference[] DeduplicateCharacterRefs(IEnumerable<CharacterReference> refs) =>
        refs.GroupBy(r => (r.WorkId, r.CharacterId))
            .Select(group => group.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Evidence)) ?? group.Last())
            .ToArray();

    private static string TrimText(string value, int maxLen)
    {
        string t = value.Trim();
        return t.Length > maxLen ? t[..maxLen].TrimEnd() : t;
    }

    private static bool SequenceEqualIgnoreCase(string[]? left, string[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
            if (!string.Equals(left[i], right[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
