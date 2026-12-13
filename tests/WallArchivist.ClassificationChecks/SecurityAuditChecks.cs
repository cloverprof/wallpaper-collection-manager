using System.IO;
using System.IO.Compression;
using System.Text;
using WallArchivist.Classification;

internal static class SecurityAuditChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. GZip bomb inside compact code (>8 MB decompressed) must be rejected cleanly
        byte[] bombRaw = new byte[9 * 1024 * 1024];
        Array.Fill(bombRaw, (byte)'A');
        using var gzStream = new MemoryStream();
        using (var gz = new GZipStream(gzStream, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(bombRaw, 0, bombRaw.Length);
        string bombCode = CommunityClassification.CompactPackPrefix + Convert.ToBase64String(gzStream.ToArray());
        check(!CommunityClassification.TryExtractCompactCode(bombCode, out _, out _),
            "GZip bomb inside compact code (>8 MB decompressed) is rejected cleanly");

        // 2. Oversized Base64 compact code (>12 MB chars) rejected before Base64 decode
        string hugeB64 = CommunityClassification.CompactDeltaPrefix + new string('A', 12 * 1024 * 1024 + 16);
        check(!CommunityClassification.TryExtractCompactCode(hugeB64, out _, out _),
            "Oversized Base64 compact code is rejected before decoding");

        // 3. DownloadCommunityPayloadFromUrlAsync rejects non-HTTP(S) schemes (e.g. file://)
        bool fileSchemeBlocked = false;
        try
        {
            _ = CommunityClassification.DownloadCommunityPayloadFromUrlAsync(
                "file:///C:/Windows/System32/drivers/etc/hosts", forceDirect: true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (InvalidDataException) { fileSchemeBlocked = true; }
        check(fileSchemeBlocked, "Community URL downloader rejects file:// scheme");

        // 4. WallpaperSharePack strips BiDi overrides, control chars, traversal in set folder names, and enforces length caps
        string nastyTitle = "Safe\u202EEvil\x00\x07Title" + new string('X', 400);
        string nastyFolder = "../../secret\\folder\u202E\x01";
        string nastyJson = $$"""
        {
          "format": "{{WallpaperSharePack.CurrentFormat}}",
          "version": 1,
          "title": {{System.Text.Json.JsonSerializer.Serialize(nastyTitle)}},
          "note": "line1\nline2\u202E\u0000",
          "items": [
            {
              "workshopId": "1234567890",
              "title": "Demo\u202E\u0000Title",
              "customDisplayName": "Alias\u0007\u2066Name",
              "rating": "Everyone",
              "sizeBytes": -100,
              "customTags": ["tag1\u202E", "tag1", "   ", "\u0000"]
            }
          ],
          "wallpaperSet": {
            "name": {{System.Text.Json.JsonSerializer.Serialize(nastyFolder)}},
            "wallpapers": [{"key": "workshop:1234567890", "title": "Demo"}],
            "children": []
          }
        }
        """;
        var parsed = WallpaperSharePack.Parse(nastyJson);
        check(parsed.Title.Length <= 256 && !parsed.Title.Contains('\u202E') && !parsed.Title.Contains('\0'),
            "SharePack sanitizes title length, BiDi overrides, and control chars");
        check(parsed.Note is not null && parsed.Note.Contains('\n') && !parsed.Note.Contains('\u202E') && !parsed.Note.Contains('\0'),
            "SharePack keeps newlines in note while stripping BiDi and control chars");
        check(parsed.Items[0].SizeBytes == 0 && parsed.Items[0].CustomTags?.SequenceEqual(["tag1"]) == true,
            "SharePack clamps negative size and sanitizes/deduplicates custom tags");
        check(parsed.WallpaperSet is not null && !parsed.WallpaperSet.Name.Contains("..")
            && !parsed.WallpaperSet.Name.Contains('/') && !parsed.WallpaperSet.Name.Contains('\\')
            && !parsed.WallpaperSet.Name.Contains('\u202E'),
            "SharePack sanitizes wallpaperSet folder names against path traversal and BiDi spoofing");

        // 5. Oversized share pack (>16 MB) rejected immediately
        bool hugePackRejected = false;
        try { _ = WallpaperSharePack.Parse(new string(' ', WallpaperSharePack.MaxSharePackBytes + 128)); }
        catch (InvalidDataException) { hugePackRejected = true; }
        check(hugePackRejected, "Oversized >16 MB SharePack rejected immediately");

        Console.WriteLine("Security audit checks passed (5 suites).");
    }
}
