using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

/// <summary>
/// Pure-.NET parser for Steam creator identities (SteamID64, Steam3 <c>[U:1:n]</c>,
/// legacy <c>STEAM_0:x:y</c>, profile URLs, vanity URLs, bare vanity tokens, Workshop item URLs/IDs,
/// and free-text persona names) with zero catastrophic-backtracking risk (§3.2).
/// </summary>
internal static partial class WorkshopCreatorInputParser
{
    public const ulong SteamId64Base = 76561197960265728UL;
    public const int MaxCreatorScope = 5;

    private static readonly char[] PrimaryDelimiters = [',', '，', '、', ';', '；', '\r', '\n'];

    [GeneratedRegex(@"^\[U:1:(\d{1,10})\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Steam3Regex();

    [GeneratedRegex(@"^STEAM_[0-5]:([01]):(\d{1,10})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex SteamLegacyRegex();

    [GeneratedRegex(@"steamcommunity\.com/profiles/(\d{17})(?:/|\?|#|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex ProfileUrlRegex();

    [GeneratedRegex(@"steamcommunity\.com/id/([A-Za-z0-9_-]{2,32})(?:/|\?|#|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex VanityUrlRegex();

    [GeneratedRegex(@"(?:steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s]*\bid=(\d{6,15})|steam://url/CommunityFilePage/(\d{6,15}))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex WorkshopItemUrlRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{2,32}$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex BareVanityRegex();

    public static bool IsValidSteamId64(ulong value) =>
        value >= SteamId64Base && value <= 76561199999999999UL;

    public static bool TryParseSteamId64(string? raw, out ulong steamId64)
    {
        steamId64 = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length == 17 && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong v) && IsValidSteamId64(v))
        {
            steamId64 = v;
            return true;
        }
        return false;
    }

    public static bool TryParseSteam3(string? raw, out ulong steamId64)
    {
        steamId64 = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var m = Steam3Regex().Match(raw.Trim());
        if (!m.Success) return false;
        if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong accountId) && accountId > 0)
        {
            steamId64 = SteamId64Base + accountId;
            return IsValidSteamId64(steamId64);
        }
        return false;
    }

    public static bool TryParseSteamLegacy(string? raw, out ulong steamId64)
    {
        steamId64 = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var m = SteamLegacyRegex().Match(raw.Trim());
        if (!m.Success) return false;
        if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong y)
            && ulong.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong z))
        {
            ulong accountId = (z * 2UL) + y;
            if (accountId > 0)
            {
                steamId64 = SteamId64Base + accountId;
                return IsValidSteamId64(steamId64);
            }
        }
        return false;
    }

    /// <summary>
    /// Detects a single Steam profile or vanity URL in pasted search-box text for the paste-hint banner.
    /// </summary>
    public static bool TryDetectProfileUrl(string? raw, out WorkshopCreatorInput detected)
    {
        detected = default!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (!s.Contains("steamcommunity.com/", StringComparison.OrdinalIgnoreCase))
            return false;

        var profMatch = ProfileUrlRegex().Match(s);
        if (profMatch.Success
            && ulong.TryParse(profMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id64)
            && IsValidSteamId64(id64))
        {
            detected = new WorkshopCreatorInput(s, WorkshopCreatorInputKind.ProfileUrl, SteamId64: id64);
            return true;
        }

        var vanityMatch = VanityUrlRegex().Match(s);
        if (vanityMatch.Success)
        {
            detected = new WorkshopCreatorInput(s, WorkshopCreatorInputKind.VanityUrl, Vanity: vanityMatch.Groups[1].Value);
            return true;
        }

        return false;
    }

    public static WorkshopCreatorInput[] Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];

        var tokens = new List<string>(4);
        foreach (string part in raw.Split(PrimaryDelimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0) continue;

            // URLs and structured Steam IDs can also be space-separated.
            if (ContainsWhitespace(trimmed) && LooksLikeSpaceSeparatedStructuredList(trimmed))
            {
                foreach (string sub in trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (sub.Length > 0) tokens.Add(sub);
                }
            }
            else
            {
                tokens.Add(trimmed);
            }
        }

        var results = new List<WorkshopCreatorInput>(tokens.Count);
        var seenKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < tokens.Count; i++)
        {
            var parsed = ParseSingleToken(tokens[i]);
            string dedupKey = parsed.Kind switch
            {
                WorkshopCreatorInputKind.SteamId64 or WorkshopCreatorInputKind.ProfileUrl => $"id:{parsed.SteamId64}",
                WorkshopCreatorInputKind.VanityUrl => $"vanity:{parsed.Vanity}",
                WorkshopCreatorInputKind.ItemOwnerLookup => $"item:{parsed.WorkshopItemId}",
                _ => $"raw:{parsed.RawToken}"
            };
            if (seenKey.Add(dedupKey))
                results.Add(parsed);
        }

        return results.ToArray();
    }

    public static WorkshopCreatorInput ParseSingleToken(string token)
    {
        string s = (token ?? "").Trim();
        if (s.Length == 0)
            return new WorkshopCreatorInput("", WorkshopCreatorInputKind.FreeTextName);

        if (TryParseSteamId64(s, out ulong id64)
            || TryParseSteam3(s, out id64)
            || TryParseSteamLegacy(s, out id64))
        {
            return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.SteamId64, SteamId64: id64);
        }

        var profMatch = ProfileUrlRegex().Match(s);
        if (profMatch.Success
            && ulong.TryParse(profMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong profId)
            && IsValidSteamId64(profId))
        {
            return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.ProfileUrl, SteamId64: profId);
        }

        var vanityMatch = VanityUrlRegex().Match(s);
        if (vanityMatch.Success)
            return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.VanityUrl, Vanity: vanityMatch.Groups[1].Value);

        var itemMatch = WorkshopItemUrlRegex().Match(s);
        if (itemMatch.Success)
        {
            string idText = itemMatch.Groups[1].Success ? itemMatch.Groups[1].Value : itemMatch.Groups[2].Value;
            if (ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong itemId) && itemId > 0)
                return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.ItemOwnerLookup, WorkshopItemId: itemId);
        }

        // Bare numeric 6..15 digit Workshop item ID (17-digit SteamID64 already matched above)
        if (s.Length is >= 6 and <= 15 && IsAllAsciiDigits(s)
            && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bareItemId)
            && bareItemId > 0)
        {
            return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.ItemOwnerLookup, WorkshopItemId: bareItemId);
        }

        if (BareVanityRegex().IsMatch(s))
            return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.MaybeVanity, Vanity: s);

        return new WorkshopCreatorInput(s, WorkshopCreatorInputKind.FreeTextName);
    }

    private static bool ContainsWhitespace(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsWhiteSpace(value[i])) return true;
        }
        return false;
    }

    private static bool IsAllAsciiDigits(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i])) return false;
        }
        return true;
    }

    private static bool LooksLikeSpaceSeparatedStructuredList(string segment)
    {
        string[] parts = segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            bool structured = TryParseSteamId64(p, out _)
                || TryParseSteam3(p, out _)
                || TryParseSteamLegacy(p, out _)
                || p.Contains("steamcommunity.com/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)
                || (p.Length is >= 6 and <= 15 && IsAllAsciiDigits(p));
            if (!structured) return false;
        }
        return true;
    }
}
