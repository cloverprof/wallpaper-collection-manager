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
        if (!TryGetObject(root, "data", out var data))
            return null;

        var workAliasCandidates = new List<string>(MaxAliasesPerResult);
        var workChars = new List<WorkshopWorkCharacterSummary>(MaxCharactersPerResult);
        string? workDisplay = null;
        string? workId = null;
        bool workExact = false;

        if (TryGetObject(data, "works", out var worksPage)
            && TryGetArray(worksPage, "media", out var mediaArr)
            && TryGetFirstObject(mediaArr, out var topMedia))
        {
            if (TryGetInt32(topMedia, "id", out int parsedWorkId))
                workId = $"anilist:{parsedWorkId}";

            if (TryGetObject(topMedia, "title", out var titleObj))
            {
                string? english = TryGetString(titleObj, "english");
                string? romaji = TryGetString(titleObj, "romaji");
                string? native = TryGetString(titleObj, "native");
                workDisplay = english ?? romaji ?? native;
                AddIfPresent(workAliasCandidates, english);
                AddIfPresent(workAliasCandidates, romaji);
                AddIfPresent(workAliasCandidates, native);
            }

            if (TryGetArray(topMedia, "synonyms", out var synArr))
            {
                foreach (var syn in synArr.EnumerateArray())
                {
                    if (syn.ValueKind == JsonValueKind.String)
                        AddIfPresent(workAliasCandidates, syn.GetString());
                }
            }

            workExact = workAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (TryGetObject(topMedia, "characters", out var charsConn)
                && TryGetArray(charsConn, "edges", out var edges))
            {
                var seenChars = new HashSet<string>(StringComparer.Ordinal);
                int idx = 0;
                foreach (var edge in edges.EnumerateArray())
                {
                    if (workChars.Count >= MaxCharactersPerResult) break;
                    if (!TryGetObject(edge, "node", out var node)
                        || !TryGetObject(node, "name", out var nameObj))
                        continue;

                    string? full = TryGetString(nameObj, "full");
                    string? native = TryGetString(nameObj, "native");
                    string? primary = full ?? native;
                    if (string.IsNullOrWhiteSpace(primary)) continue;

                    string key = TextKey.Normalize(primary);
                    if (key.Length == 0 || !seenChars.Add(key)) continue;

                    var cAliases = new List<string>(4);
                    AddIfPresent(cAliases, native);
                    AddIfPresent(cAliases, full);
                    if (TryGetArray(nameObj, "alternative", out var altArr))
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

        if (TryGetObject(data, "chars", out var charsPage)
            && TryGetArray(charsPage, "characters", out var charsArr)
            && TryGetFirstObject(charsArr, out var topChar))
        {
            if (TryGetObject(topChar, "name", out var nameObj))
            {
                AddIfPresent(charAliasCandidates, TryGetString(nameObj, "full"));
                AddIfPresent(charAliasCandidates, TryGetString(nameObj, "native"));
                if (TryGetArray(nameObj, "alternative", out var altArr))
                {
                    foreach (var alt in altArr.EnumerateArray())
                    {
                        if (alt.ValueKind == JsonValueKind.String)
                            AddIfPresent(charAliasCandidates, alt.GetString());
                    }
                }
            }
            charExact = charAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (TryGetObject(topChar, "media", out var charMedia)
                && TryGetArray(charMedia, "nodes", out var mediaNodes)
                && TryGetFirstObject(mediaNodes, out var firstMediaNode)
                && TryGetObject(firstMediaNode, "title", out var mTitle))
            {
                inferredWorkTitle = TryGetString(mTitle, "english")
                    ?? TryGetString(mTitle, "romaji")
                    ?? TryGetString(mTitle, "native");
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

    internal static bool TryParseTopBangumiSubject(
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

        if (!TryGetArray(root, "data", out var dataArr)
            || dataArr.GetArrayLength() == 0)
            return false;

        // Prefer an exact normalized match among top 3 subjects; otherwise take the #1 ranked hit.
        JsonElement? best = null;
        foreach (var item in dataArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            string n = TryGetString(item, "name") ?? "";
            string nCn = TryGetString(item, "name_cn") ?? "";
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
        subjectId = TryGetInt32(chosen, "id", out int parsedId) ? parsedId : 0;
        name = TryGetString(chosen, "name") ?? "";
        nameCn = TryGetString(chosen, "name_cn") ?? "";
        return subjectId > 0 || name.Length > 0 || nameCn.Length > 0;
    }

    internal static void ParseBangumiSubjectCharacters(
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
            if (item.ValueKind != JsonValueKind.Object) continue;

            string relation = TryGetString(item, "relation") ?? "";
            if (relation.Length > 0
                && !string.Equals(relation, "主角", StringComparison.Ordinal)
                && !string.Equals(relation, "配角", StringComparison.Ordinal))
            {
                continue;
            }

            string? name = TryGetString(item, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;

            string key = TextKey.Normalize(name);
            if (key.Length == 0 || !seenKeys.Add(key)) continue;

            int cid = TryGetInt32(item, "id", out int parsedCid) ? parsedCid : idx;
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

    internal static bool TryParseTopBangumiCharacterId(JsonElement root, out int charId, out string name)
    {
        charId = 0;
        name = "";
        if (!TryGetArray(root, "data", out var dataArr)
            || !TryGetFirstObject(dataArr, out var first))
            return false;

        charId = TryGetInt32(first, "id", out int parsedId) ? parsedId : 0;
        name = TryGetString(first, "name") ?? "";
        return charId > 0;
    }

    internal static void ExtractBangumiCharacterInfoboxAliases(JsonElement root, List<string> target)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        AddIfPresent(target, TryGetString(root, "name"));
        if (!TryGetArray(root, "infobox", out var infobox))
            return;

        foreach (var entry in infobox.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;

            string key = TryGetString(entry, "key") ?? "";
            if (!TryGetPropertySafe(entry, "value", out var val)) continue;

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
                            AddIfPresent(target, TryGetString(item, "v"));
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

    private static bool TryGetObject(JsonElement obj, string propName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }
        value = default;
        return false;
    }

    private static bool TryGetArray(JsonElement obj, string propName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out value)
            && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }
        value = default;
        return false;
    }

    private static bool TryGetPropertySafe(JsonElement obj, string propName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propName, out value))
            return true;
        value = default;
        return false;
    }

    private static bool TryGetFirstObject(JsonElement array, out JsonElement value)
    {
        if (array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    value = item;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetInt32(JsonElement obj, string propName, out int value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string propName)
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
