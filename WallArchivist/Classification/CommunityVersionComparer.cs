using System.Globalization;

namespace WallArchivist.Classification;

/// <summary>
/// Strict monotonic version comparison for community classification manifests so older remote
/// mirrors never trigger false "new version available" banners or downgrade newer local catalogs.
/// </summary>
internal static class CommunityVersionComparer
{
    public static bool TryParseVersion(string? raw, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string trimmed = raw.Trim();
        if (trimmed.Length > 1 && trimmed[0] is 'v' or 'V')
            trimmed = trimmed[1..];

        string[] segments = trimmed.Split('.');
        if (segments.Length == 0) return false;

        var parsed = new int[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 0
                || !int.TryParse(segments[i], NumberStyles.None, CultureInfo.InvariantCulture, out int num))
            {
                return false;
            }
            parsed[i] = num;
        }
        parts = parsed;
        return true;
    }

    public static int CompareVersionStrings(string? left, string? right)
    {
        if (!TryParseVersion(left, out var leftParts) || !TryParseVersion(right, out var rightParts))
            return string.Compare(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
        return CompareParts(leftParts, rightParts);
    }

    public static bool IsStrictlyNewer(
        CommunityPackManifest remote,
        string? localSha256,
        string? localVersion,
        DateTimeOffset? localUpdatedAt = null)
    {
        if (!string.IsNullOrWhiteSpace(localSha256)
            && string.Equals(localSha256, remote.Sha256, StringComparison.OrdinalIgnoreCase))
            return false;

        if (TryParseVersion(remote.Version, out var remoteParts)
            && TryParseVersion(localVersion, out var localParts))
        {
            int cmp = CompareParts(remoteParts, localParts);
            if (cmp != 0) return cmp > 0;
            return localUpdatedAt is { } localTime
                && remote.UpdatedAt != default
                && remote.UpdatedAt > localTime;
        }

        if (localUpdatedAt is { } localTs && remote.UpdatedAt != default)
            return remote.UpdatedAt > localTs;

        // Legacy callers that provide only a SHA-256 without local version/timestamp keep hash-mismatch behavior.
        return string.IsNullOrWhiteSpace(localVersion) && localUpdatedAt is null;
    }

    private static int CompareParts(int[] left, int[] right)
    {
        int count = Math.Max(left.Length, right.Length);
        for (int i = 0; i < count; i++)
        {
            int lv = i < left.Length ? left[i] : 0;
            int rv = i < right.Length ? right[i] : 0;
            int cmp = lv.CompareTo(rv);
            if (cmp != 0) return cmp;
        }
        return 0;
    }
}
