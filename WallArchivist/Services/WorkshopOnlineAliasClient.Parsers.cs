using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class WorkshopOnlineAliasClient
{
    internal static WorkshopAliasResolution? ParseAniListResponse(
        JsonElement root,
        string rawQuery,
        string normalizedQuery)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        var workAliasCandidates = new List<string>(MaxAliasesPerResult);
        var workChars = new List<WorkshopWorkCharacterSummary>(MaxCharactersPerResult);
        string? workDisplay = null;
        string? workId = null;
        bool workExact = false;

        if (data.TryGetProperty("works", out var worksPage)
            && worksPage.TryGetProperty("media", out var mediaArr)
            && mediaArr.ValueKind == JsonValueKind.Array
            && mediaArr.GetArrayLength() > 0)
        {
            var topMedia = mediaArr[0];
            if (topMedia.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                workId = $"anilist:{idEl.GetInt32()}";

            if (topMedia.TryGetProperty("title", out var titleObj) && titleObj.ValueKind == JsonValueKind.Object)
            {
                string? english = GetOptionalString(titleObj, "english");
                string? romaji = GetOptionalString(titleObj, "romaji");
                string? native = GetOptionalString(titleObj, "native");
                workDisplay = english ?? romaji ?? native;
                AddIfPresent(workAliasCandidates, english);
                AddIfPresent(workAliasCandidates, romaji);
                AddIfPresent(workAliasCandidates, native);
            }

            if (topMedia.TryGetProperty("synonyms", out var synArr) && synArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var syn in synArr.EnumerateArray())
                {
                    if (syn.ValueKind == JsonValueKind.String)
                        AddIfPresent(workAliasCandidates, syn.GetString());
                }
            }

            workExact = workAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (topMedia.TryGetProperty("characters", out var charsConn)
                && charsConn.TryGetProperty("edges", out var edges)
                && edges.ValueKind == JsonValueKind.Array)
            {
                var seenChars = new HashSet<string>(StringComparer.Ordinal);
                int idx = 0;
                foreach (var edge in edges.EnumerateArray())
                {
                    if (workChars.Count >= MaxCharactersPerResult) break;
                    if (!edge.TryGetProperty("node", out var node)
                        || !node.TryGetProperty("name", out var nameObj)
                        || nameObj.ValueKind != JsonValueKind.Object)
                        continue;

                    string? full = GetOptionalString(nameObj, "full");
                    string? native = GetOptionalString(nameObj, "native");
                    string? primary = full ?? native;
                    if (string.IsNullOrWhiteSpace(primary)) continue;

                    string key = TextKey.Normalize(primary);
                    if (key.Length == 0 || !seenChars.Add(key)) continue;

                    var cAliases = new List<string>(4);
                    AddIfPresent(cAliases, native);
                    AddIfPresent(cAliases, full);
                    if (nameObj.TryGetProperty("alternative", out var altArr) && altArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var alt in altArr.EnumerateArray())
                        {
                            if (alt.ValueKind == JsonValueKind.String)
                                AddIfPresent(cAliases, alt.GetString());
                        }
                    }

                    string[] dedupedCharAliases = BuildAliasTerms(key, cAliases, WorkshopAliasSource.AniList, 6)
                        .Select(static t => t.DisplayText)
                        .ToArray();

                    workChars.Add(new WorkshopWorkCharacterSummary(
                        CharacterId: $"{workId ?? "anilist"}/c{idx}",
                        DisplayName: primary,
                        Aliases: dedupedCharAliases,
                        Popularity: 500 - idx * 10,
                        Source: WorkshopAliasSource.AniList));
                    idx++;
                }
            }
        }

        // Direct character matches from the same GraphQL roundtrip.
        var charAliasCandidates = new List<string>(MaxAliasesPerResult);
        bool charExact = false;
        string? inferredWorkTitle = null;

        if (data.TryGetProperty("chars", out var charsPage)
            && charsPage.TryGetProperty("characters", out var charsArr)
            && charsArr.ValueKind == JsonValueKind.Array
            && charsArr.GetArrayLength() > 0)
        {
            var topChar = charsArr[0];
            if (topChar.TryGetProperty("name", out var nameObj) && nameObj.ValueKind == JsonValueKind.Object)
            {
                AddIfPresent(charAliasCandidates, GetOptionalString(nameObj, "full"));
                AddIfPresent(charAliasCandidates, GetOptionalString(nameObj, "native"));
                if (nameObj.TryGetProperty("alternative", out var altArr) && altArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var alt in altArr.EnumerateArray())
                    {
                        if (alt.ValueKind == JsonValueKind.String)
                            AddIfPresent(charAliasCandidates, alt.GetString());
                    }
                }
            }
            charExact = charAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (topChar.TryGetProperty("media", out var charMedia)
                && charMedia.TryGetProperty("nodes", out var mediaNodes)
                && mediaNodes.ValueKind == JsonValueKind.Array
                && mediaNodes.GetArrayLength() > 0
                && mediaNodes[0].TryGetProperty("title", out var mTitle))
            {
                inferredWorkTitle = GetOptionalString(mTitle, "english")
                    ?? GetOptionalString(mTitle, "romaji")
                    ?? GetOptionalString(mTitle, "native");
            }
        }

        bool preferCharacter = charAliasCandidates.Count > 0 && (charExact && !workExact || workAliasCandidates.Count == 0);
        if (preferCharacter)
        {
            var terms = BuildAliasTerms(normalizedQuery, charAliasCandidates, WorkshopAliasSource.AniList, MaxAliasesPerResult);
            if (terms.Count == 0) return null;

            WorkshopWorkSummary? inferredWork = !string.IsNullOrWhiteSpace(inferredWorkTitle)
                ? new WorkshopWorkSummary("anilist:inferred", inferredWorkTitle, [], 100, WorkshopAliasSource.AniList)
                : null;

            return new WorkshopAliasResolution(
                RawQuery: rawQuery,
                NormalizedQuery: normalizedQuery,
                IsExactMatch: charExact,
                IsWorkMatch: false,
                Source: WorkshopAliasSource.AniList,
                Aliases: terms,
                MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, terms.Select(static t => t.DisplayText)),
                MatchedWork: inferredWork,
                RelatedCharacters: []);
        }

        if (workAliasCandidates.Count > 0 || workChars.Count > 0)
        {
            var terms = BuildAliasTerms(normalizedQuery, workAliasCandidates, WorkshopAliasSource.AniList, MaxAliasesPerResult);
            if (terms.Count == 0 && workChars.Count == 0) return null;

            WorkshopWorkSummary? summary = !string.IsNullOrWhiteSpace(workDisplay)
                ? new WorkshopWorkSummary(
                    workId ?? "anilist:work",
                    workDisplay,
                    terms.Select(static t => t.DisplayText).Take(6).ToArray(),
                    500,
                    WorkshopAliasSource.AniList)
                : null;

            return new WorkshopAliasResolution(
                RawQuery: rawQuery,
                NormalizedQuery: normalizedQuery,
                IsExactMatch: workExact,
                IsWorkMatch: true,
                Source: WorkshopAliasSource.AniList,
                Aliases: terms,
                MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, terms.Select(static t => t.DisplayText)),
                MatchedWork: summary,
                RelatedCharacters: workChars);
        }

        return null;
    }

    private static bool TryParseTopBangumiSubject(
        JsonElement root,
        string normalizedQuery,
        out int subjectId,
        out string name,
        out string nameCn,
        out bool exactMatch)
    {
        subjectId = 0;
        name = "";
        nameCn = "";
        exactMatch = false;

        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
            return false;

        // Prefer an exact normalized match among top 3 subjects; otherwise take the #1 ranked hit.
        JsonElement? best = null;
        foreach (var item in dataArr.EnumerateArray())
        {
            string n = GetOptionalString(item, "name") ?? "";
            string nCn = GetOptionalString(item, "name_cn") ?? "";
            bool isExact = string.Equals(TextKey.Normalize(n), normalizedQuery, StringComparison.Ordinal)
                || string.Equals(TextKey.Normalize(nCn), normalizedQuery, StringComparison.Ordinal);

            if (best is null || isExact)
            {
                best = item;
                if (isExact)
                {
                    exactMatch = true;
                    break;
                }
            }
        }

        if (best is not { } chosen) return false;
        subjectId = chosen.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
        name = GetOptionalString(chosen, "name") ?? "";
        nameCn = GetOptionalString(chosen, "name_cn") ?? "";
        return subjectId > 0 || name.Length > 0 || nameCn.Length > 0;
    }

    private static void ParseBangumiSubjectCharacters(
        JsonElement root,
        int subjectId,
        List<WorkshopWorkCharacterSummary> output,
        HashSet<string> seenKeys)
    {
        if (root.ValueKind != JsonValueKind.Array) return;
        int idx = 0;
        foreach (var item in root.EnumerateArray())
        {
            if (output.Count >= MaxCharactersPerResult) break;
            string relation = GetOptionalString(item, "relation") ?? "";
            if (relation.Length > 0
                && !string.Equals(relation, "主角", StringComparison.Ordinal)
                && !string.Equals(relation, "配角", StringComparison.Ordinal))
            {
                continue;
            }

            string? name = GetOptionalString(item, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;

            string key = TextKey.Normalize(name);
            if (key.Length == 0 || !seenKeys.Add(key)) continue;

            int cid = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : idx;
            int pop = string.Equals(relation, "主角", StringComparison.Ordinal) ? 900 - idx * 5 : 600 - idx * 5;
            output.Add(new WorkshopWorkCharacterSummary(
                CharacterId: $"bgm:{subjectId}/{cid}",
                DisplayName: name.Trim(),
                Aliases: [],
                Popularity: pop,
                Source: WorkshopAliasSource.Bangumi));
            idx++;
        }
    }

    private static bool TryParseTopBangumiCharacterId(JsonElement root, out int charId, out string name)
    {
        charId = 0;
        name = "";
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
            return false;

        var first = dataArr[0];
        charId = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
        name = GetOptionalString(first, "name") ?? "";
        return charId > 0;
    }

    internal static void ExtractBangumiCharacterInfoboxAliases(JsonElement root, List<string> target)
    {
        AddIfPresent(target, GetOptionalString(root, "name"));
        if (!root.TryGetProperty("infobox", out var infobox) || infobox.ValueKind != JsonValueKind.Array)
            return;

        foreach (var entry in infobox.EnumerateArray())
        {
            string key = GetOptionalString(entry, "key") ?? "";
            if (!entry.TryGetProperty("value", out var val)) continue;

            if (string.Equals(key, "简体中文名", StringComparison.Ordinal))
            {
                if (val.ValueKind == JsonValueKind.String)
                    AddIfPresent(target, val.GetString());
            }
            else if (string.Equals(key, "别名", StringComparison.Ordinal))
            {
                if (val.ValueKind == JsonValueKind.String)
                {
                    AddIfPresent(target, val.GetString());
                }
                else if (val.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in val.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            AddIfPresent(target, item.GetString());
                        else if (item.ValueKind == JsonValueKind.Object)
                            AddIfPresent(target, GetOptionalString(item, "v"));
                    }
                }
            }
        }
    }

    private static List<WorkshopAliasTerm> BuildAliasTerms(
        string normalizedQuery,
        IEnumerable<string> rawCandidates,
        WorkshopAliasSource source,
        int limit)
    {
        var results = new List<WorkshopAliasTerm>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (normalizedQuery.Length > 0)
            seen.Add(normalizedQuery);

        foreach (string raw in rawCandidates)
        {
            if (results.Count >= limit) break;
            string? cleaned = WorkshopAliasIndex.CleanSearchAlias(raw);
            if (cleaned is null) continue;
            string key = TextKey.Normalize(cleaned);
            if (key.Length == 0 || !seen.Add(key)) continue;
            results.Add(new WorkshopAliasTerm(cleaned, key, source, WorkshopAliasIndex.ClassifyScript(cleaned)));
        }

        return results;
    }

    private static string? GetOptionalString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out var el)
            && el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        return null;
    }

    private static void AddIfPresent(List<string> target, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            target.Add(value.Trim());
    }
}
