using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

/// <summary>
/// Classification result of pasting text or typing into the single unified Workshop search box.
/// </summary>
internal enum WorkshopPasteKind
{
    Empty,
    KeywordSearch,
    SingleWorkshopItem,
    CollectionUrl,
    BatchList
}

/// <summary>
/// Parsed routing decision for one-box Workshop input.
/// </summary>
internal sealed record WorkshopPasteAnalysis(
    WorkshopPasteKind Kind,
    string NormalizedSearchText,
    string[] ExcludedTerms,
    ulong? WorkshopId = null,
    ulong? CollectionId = null,
    ulong[]? BatchIds = null,
    string[]? BatchQueries = null);

/// <summary>
/// Parses unified Workshop search-box inputs: keywords, negative exclusions (<c>-word</c>),
/// single item URLs/IDs, collection URLs, and multi-line batch pastes.
/// </summary>
internal static class WorkshopInputParser
{
    private static readonly Regex ExplicitCollectionPattern = new(
        @"(?:collection(?:id)?[:=](\d{6,15})|steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s""'<>]*?\bid=(\d{6,15})[^\s""'<>]*?\b(?:collection|section=collections)\b|steamcommunity\.com/workshop/browse/\?[^\s""'<>]*?\bsection=collections\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchTokenPattern = new(
        @"(?<excluded>[-－](?:[""“「＂](?<exquoted>[^""”」＂]+)[""”」＂]|(?<exword>\S+)))|(?<pos>[""“「＂][^""”」＂]+[""”」＂]|\S+)",
        RegexOptions.Compiled);

    public static WorkshopPasteAnalysis Analyze(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new(WorkshopPasteKind.Empty, "", []);

        string trimmed = rawInput.Trim();
        bool hasMultipleLines = trimmed.IndexOfAny(['\r', '\n']) >= 0;

        if (!hasMultipleLines)
        {
            var colMatch = ExplicitCollectionPattern.Match(trimmed);
            if (colMatch.Success)
            {
                string idText = colMatch.Groups[1].Success ? colMatch.Groups[1].Value : colMatch.Groups[2].Value;
                if (ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong colId) && colId != 0)
                    return new(WorkshopPasteKind.CollectionUrl, "", [], CollectionId: colId);
            }

            if (trimmed.Contains("section=collections", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(trimmed, UriKind.Absolute, out _))
            {
                var idsInUrl = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
                return new(
                    WorkshopPasteKind.CollectionUrl,
                    "",
                    [],
                    CollectionId: idsInUrl.Ids.Length > 0 ? idsInUrl.Ids[0] : null);
            }

            var parsedIds = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
            if (parsedIds.Ids.Length == 1 && IsSingleIdOrUrlToken(trimmed))
                return new(WorkshopPasteKind.SingleWorkshopItem, "", [], WorkshopId: parsedIds.Ids[0]);

            if (parsedIds.Ids.Length > 1)
                return new(WorkshopPasteKind.BatchList, "", [], BatchIds: parsedIds.Ids);

            var (positive, excluded) = ParseSearchTerms(trimmed);
            return new(WorkshopPasteKind.KeywordSearch, positive, excluded);
        }

        var batchIds = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
        var batchQueries = WorkshopSubscriptions.ParseBatchSearchQueries(trimmed);
        if (batchIds.Ids.Length == 1 && batchQueries.Length == 0)
            return new(WorkshopPasteKind.SingleWorkshopItem, "", [], WorkshopId: batchIds.Ids[0]);

        return new(
            WorkshopPasteKind.BatchList,
            "",
            [],
            BatchIds: batchIds.Ids.Length > 0 ? batchIds.Ids : null,
            BatchQueries: batchQueries.Length > 0 ? batchQueries : null);
    }

    public static (string PositiveQuery, string[] ExcludedTerms) ParseSearchTerms(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return ("", []);

        var positives = new List<string>();
        var excluded = new List<string>();
        var seenExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in SearchTokenPattern.Matches(rawText))
        {
            if (match.Groups["excluded"].Success)
            {
                string rawNeg = match.Groups["exquoted"].Success
                    ? match.Groups["exquoted"].Value
                    : match.Groups["exword"].Value;
                string cleaned = rawNeg.Trim();
                if (cleaned.Length > 0 && !Classification.SearchSyntax.IsMinus(cleaned[0]))
                {
                    if (seenExcluded.Add(cleaned))
                        excluded.Add(cleaned);
                }
                else if (match.Groups["excluded"].Value.Length > 0)
                {
                    positives.Add(Classification.SearchSyntax.NormalizeTokenOperators(match.Groups["excluded"].Value));
                }
                continue;
            }

            string pos = Classification.SearchSyntax.NormalizeTokenOperators(match.Groups["pos"].Value.Trim());
            if (pos.Length > 0)
                positives.Add(pos);
        }

        return (string.Join(' ', positives), excluded.ToArray());
    }

    private static bool IsSingleIdOrUrlToken(string text)
    {
        if (text.IndexOfAny([' ', '\t']) < 0)
            return true;

        string[] tokens = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 1;
    }
}
