using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public sealed partial class PersonalDataVaultService
{
    private (long ArchiveBytes, VaultManifest Manifest, Dictionary<string, byte[]> Payloads) ReadAndVerifyPackage(string zipPath)
    {
        string fullZip = Path.GetFullPath(zipPath);
        var fileInfo = new FileInfo(fullZip);
        if (!fileInfo.Exists || fileInfo.Length == 0)
            throw new InvalidDataException("Backup archive does not exist or is empty.");
        if (fileInfo.Length > MaxZipFileBytes)
            throw new InvalidDataException($"Backup archive exceeds the {MaxZipFileBytes / (1024 * 1024)} MB safety limit.");

        using var fs = new FileStream(fullZip, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);

        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException($"Backup archive entry count ({archive.Entries.Count}) is invalid.");

        // Validate EVERY entry path against ZipSlip traversal and unauthorized files before reading payloads.
        ZipArchiveEntry? manifestZipEntry = null;
        var payloadZipEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            ValidateZipEntryPath(entry.FullName);

            // Ignore benign explicit directory entries (e.g. "payload/" or "payload\" or "payload/Review/")
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            if (StringComparer.OrdinalIgnoreCase.Equals(entry.FullName, ManifestFileName))
            {
                if (manifestZipEntry is not null)
                    throw new InvalidDataException("Duplicate manifest entry in backup archive.");
                manifestZipEntry = entry;
                continue;
            }

            if (!entry.FullName.StartsWith(PayloadPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unexpected archive entry outside payload: '{entry.FullName}'.");

            string rel = NormalizeRelativePath(entry.FullName[PayloadPrefix.Length..]);
            if (string.IsNullOrEmpty(rel) || (!IsCuratedPayloadFile(rel) && !IsLegacyIgnoredPayloadFile(rel)))
                throw new InvalidDataException($"Backup archive contains non-curated or unsafe file: '{entry.FullName}'.");

            if (!payloadZipEntries.TryAdd(rel, entry))
                throw new InvalidDataException($"Duplicate payload file '{rel}' in backup archive.");
        }

        if (manifestZipEntry is null)
            throw new InvalidDataException("Backup archive is missing vault-manifest.json.");

        long cumulativeBytes = 0;
        byte[] manifestBytes = ReadBoundedZipEntry(manifestZipEntry, MaxSinglePayloadFileBytes, ref cumulativeBytes);
        var manifest = JsonSerializer.Deserialize(manifestBytes, AppStoresJsonContext.Vault.VaultManifest)
            ?? throw new InvalidDataException("Backup manifest could not be parsed.");

        if (manifest.SchemaVersion != CurrentSchemaVersion || manifest.Files is null || manifest.Summary is null)
            throw new InvalidDataException($"Unsupported backup schema version: {manifest.SchemaVersion}.");

        var verifiedPayloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var seenInManifest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int verifiedCount = 0;

        foreach (var fileMeta in manifest.Files)
        {
            if (fileMeta is null || string.IsNullOrWhiteSpace(fileMeta.RelativePath) || string.IsNullOrWhiteSpace(fileMeta.Sha256))
                throw new InvalidDataException("Manifest contains an incomplete file entry.");

            string rel = NormalizeRelativePath(fileMeta.RelativePath);
            bool isLegacyIgnored = IsLegacyIgnoredPayloadFile(rel);
            if (!IsCuratedPayloadFile(rel) && !isLegacyIgnored)
                throw new InvalidDataException($"Manifest references non-curated path: '{fileMeta.RelativePath}'.");
            if (!seenInManifest.Add(rel))
                throw new InvalidDataException($"Manifest contains duplicate path: '{rel}'.");
            if (!payloadZipEntries.TryGetValue(rel, out var zipEntry))
                throw new InvalidDataException($"Manifest file '{rel}' is missing from archive.");

            byte[] payloadBytes = ReadBoundedZipEntry(zipEntry, MaxBytesForPayload(rel), ref cumulativeBytes);
            if (payloadBytes.Length != fileMeta.SizeBytes)
                throw new InvalidDataException($"File size mismatch for '{rel}'.");

            string actualSha = Convert.ToHexString(SHA256.HashData(payloadBytes));
            if (!StringComparer.OrdinalIgnoreCase.Equals(actualSha, fileMeta.Sha256))
                throw new InvalidDataException($"SHA-256 integrity check failed for '{rel}'.");

            verifiedCount++;
            if (!isLegacyIgnored)
                verifiedPayloads[rel] = payloadBytes;
        }

        if (payloadZipEntries.Count != verifiedCount)
            throw new InvalidDataException("Archive contains unindexed payload files not declared in manifest.");

        return (fileInfo.Length, manifest, verifiedPayloads);
    }

    private static void ValidateZipEntryPath(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            throw new InvalidDataException("Backup archive contains an empty entry path.");
        if (fullName.Length > 260)
            throw new InvalidDataException("Backup archive entry path exceeds maximum length.");

        foreach (char c in fullName)
        {
            if (char.IsControl(c) || c == '\0' || c == ':')
                throw new InvalidDataException($"Backup archive entry contains forbidden characters: '{fullName}'.");
        }

        if (fullName.StartsWith('/') || fullName.StartsWith('\\'))
            throw new InvalidDataException($"Backup archive entry uses rooted path: '{fullName}'.");

        string unified = fullName.Replace('\\', '/');
        var segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "." || seg == "..")
                throw new InvalidDataException($"ZipSlip path traversal rejected: '{fullName}'.");
        }

        // Canonical full-path containment check against a synthetic root.
        string virtualRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "wallarchivist-zip-guard"));
        string virtualRootWithSep = virtualRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(virtualRoot, unified.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(virtualRootWithSep, StringComparison.OrdinalIgnoreCase)
            && !StringComparer.OrdinalIgnoreCase.Equals(combined, virtualRoot))
        {
            throw new InvalidDataException($"ZipSlip containment check rejected: '{fullName}'.");
        }
    }

    private static byte[] ReadBoundedZipEntry(ZipArchiveEntry entry, long maxEntryBytes, ref long totalBytesRead)
    {
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        long entryRead = 0;
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryRead += n;
            totalBytesRead += n;
            if (entryRead > maxEntryBytes)
                throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds single-file decompression limit.");
            if (totalBytesRead > MaxTotalUncompressedBytes)
                throw new InvalidDataException("Archive exceeds total uncompressed safety limit.");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private static string ResolveSafeTargetPath(string profileRoot, string curatedRelativePath)
    {
        string normalized = NormalizeRelativePath(curatedRelativePath);
        if (string.IsNullOrEmpty(normalized) || !IsCuratedPayloadFile(normalized))
            throw new InvalidDataException($"Refusing to write non-curated path '{curatedRelativePath}'.");

        string rootWithSep = Path.GetFullPath(profileRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(Path.Combine(profileRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Target path escapes profile directory: '{curatedRelativePath}'.");
        return target;
    }

    private sealed record CollectedPayloadFile(string RelativePath, byte[] Bytes, DateTimeOffset LastWriteUtc, long PayloadBytes = -1)
    {
        public long ByteLength => PayloadBytes >= 0 ? PayloadBytes : Bytes.Length;
    }

    private static List<CollectedPayloadFile> CollectCuratedFiles(string profileRoot, bool includeBinaryArtworkBytes = true)
    {
        var list = new List<CollectedPayloadFile>();
        if (!Directory.Exists(profileRoot)) return list;

        byte[]? themePresetsBytes = null;
        byte[]? appearanceBytes = null;
        foreach (string rel in CuratedRelativeFiles)
        {
            string fullPath = Path.Combine(profileRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSinglePayloadFileBytes)
                continue;
            try
            {
                byte[] bytes = ReadBoundedBytes(fullPath, MaxSinglePayloadFileBytes);
                if (bytes.Length == 0) continue;
                var mtime = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
                list.Add(new CollectedPayloadFile(rel, bytes, mtime, bytes.Length));
                if (StringComparer.OrdinalIgnoreCase.Equals(rel, ThemePresetStore.FileName))
                    themePresetsBytes = bytes;
                else if (StringComparer.OrdinalIgnoreCase.Equals(rel, AppearanceSettings.FileName))
                    appearanceBytes = bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Debug.WriteLine($"Skipping unreadable curated file {fullPath}: {ex.Message}");
            }
        }
        CollectReferencedPresetArtwork(profileRoot, themePresetsBytes, appearanceBytes, list, includeBinaryArtworkBytes);
        return list;
    }

    private static void CollectReferencedPresetArtwork(
        string profileRoot,
        byte[]? themePresetsBytes,
        byte[]? appearanceBytes,
        List<CollectedPayloadFile> target,
        bool includeBinaryArtworkBytes = true)
    {
        var referencedIds = ThemePresetStore.CollectReferencedArtworkIds(themePresetsBytes);
        CollectAppearanceArtworkId(appearanceBytes, referencedIds);
        if (referencedIds.Count == 0) return;

        long runningTotal = target.Sum(c => c.ByteLength);
        foreach (string id in referencedIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            string rel = $"{ThemePresetStore.ArtworkPathPrefix}{id}.png";
            if (!ThemePresetStore.IsPresetArtworkRelativePath(rel)) continue;
            string fullPath = ThemePresetStore.PresetArtworkPath(profileRoot, id);
            if (!File.Exists(fullPath))
            {
                string legacyPath = AppearanceSettings.LegacyArtworkPath(profileRoot, id);
                if (!File.Exists(legacyPath)) continue;
                fullPath = legacyPath;
            }

            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSinglePresetArtworkBytes) continue;
            if (runningTotal + info.Length > MaxTotalUncompressedBytes) break;
            if (target.Count >= MaxZipEntries - 1) break;
            var mtime = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            if (!includeBinaryArtworkBytes)
            {
                target.Add(new CollectedPayloadFile(rel, [], mtime, info.Length));
                runningTotal += info.Length;
                continue;
            }
            try
            {
                byte[] bytes = ReadBoundedBytes(fullPath, MaxSinglePresetArtworkBytes);
                if (bytes.Length == 0) continue;
                target.Add(new CollectedPayloadFile(rel, bytes, mtime, bytes.Length));
                runningTotal += bytes.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Debug.WriteLine($"Skipping unreadable preset artwork {fullPath}: {ex.Message}");
            }
        }
    }

    private static void CollectAppearanceArtworkId(byte[]? appearanceBytes, HashSet<string> referencedIds)
    {
        if (appearanceBytes is null || appearanceBytes.Length == 0) return;
        try
        {
            var appearance = JsonSerializer.Deserialize(StripUtf8Bom(appearanceBytes), AppStoresJsonContext.WebIndented.AppearanceSettings);
            if (appearance is { Personal: true, ArtworkId: { } id } && AppearanceSettings.ValidId(id))
                referencedIds.Add(id.ToLowerInvariant());
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Debug.WriteLine($"Could not inspect appearance artwork ID: {ex.Message}");
        }
    }

    private static void CleanupStalePresetArtwork(string targetProfile, HashSet<string> importedSet)
    {
        string artDir = ThemePresetStore.ArtworkDirectoryPath(targetProfile);
        if (!Directory.Exists(artDir)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(artDir, "*.png"))
            {
                string name = Path.GetFileName(file);
                string rel = ThemePresetStore.ArtworkPathPrefix + name;
                if (importedSet.Contains(rel)) continue;
                string stem = Path.GetFileNameWithoutExtension(name);
                if (AppearanceSettings.ValidId(stem))
                    ThemePresetStore.TryDeleteUnreferencedArtwork(targetProfile, stem);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Preset artwork cleanup warning during replace: {ex.Message}");
        }
    }

    private static VaultItemCounts ComputeCountsFromDirectory(string profileRoot)
    {
        var collected = CollectCuratedFiles(profileRoot, includeBinaryArtworkBytes: false);
        long total = collected.Sum(c => c.ByteLength);
        return ComputeCountsFromPayload(collected, total);
    }

    private static VaultItemCounts ComputeCountsFromPayload(List<CollectedPayloadFile> collected, long totalPayloadBytes)
    {
        int tracked = 0, sessions = 0, works = 0, manual = 0, overrides = 0, sets = 0, views = 0, favorites = 0, groups = 0, presets = 0, themePresets = 0;
        long totalActive = 0;

        foreach (var item in collected)
        {
            string key = item.RelativePath.ToLowerInvariant();
            if (!key.EndsWith(".json", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(item.Bytes);
                var root = doc.RootElement;
                switch (key)
                {
                    case "usage-stats.json":
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            if (root.TryGetProperty("records", out var recs) && recs.ValueKind == JsonValueKind.Object)
                            {
                                foreach (var prop in recs.EnumerateObject())
                                {
                                    tracked++;
                                    if (prop.Value.ValueKind == JsonValueKind.Object
                                        && prop.Value.TryGetProperty("activeScreenSeconds", out var act)
                                        && act.TryGetInt64(out long sec))
                                        totalActive += Math.Max(0L, sec);
                                }
                            }
                            if (root.TryGetProperty("activeSession", out var activeEl) && activeEl.ValueKind == JsonValueKind.Object)
                            {
                                if (activeEl.TryGetProperty("accumulatedActiveSeconds", out var liveAct) && liveAct.TryGetInt64(out long lsec))
                                    totalActive += Math.Max(0L, lsec);
                                if (tracked == 0) tracked = 1;
                            }
                            if (root.TryGetProperty("recentSessions", out var sess) && sess.ValueKind == JsonValueKind.Array)
                                sessions = sess.GetArrayLength();
                        }
                        break;

                    case "classification.rules.json":
                        if (root.ValueKind == JsonValueKind.Object
                            && root.TryGetProperty("works", out var worksEl)
                            && worksEl.ValueKind == JsonValueKind.Array)
                            works = worksEl.GetArrayLength();
                        break;

                    case "classification.manual.json":
                    case "classification.overrides.json":
                        if (root.ValueKind == JsonValueKind.Object)
                            manual += root.EnumerateObject().Count();
                        break;

                    case "wallpaper-theme-overrides.json":
                        if (root.ValueKind == JsonValueKind.Object)
                            overrides = root.EnumerateObject().Count();
                        break;

                    case "theme-presets.json":
                        if (root.ValueKind == JsonValueKind.Object
                            && (root.TryGetProperty("presets", out var tpEl) || root.TryGetProperty("Presets", out tpEl))
                            && tpEl.ValueKind == JsonValueKind.Array)
                            themePresets = tpEl.GetArrayLength();
                        break;

                    case "wallpaper-sets.json":
                        var (manualSets, smartSets) = WallpaperSetStore.CountEntries(root);
                        sets = manualSets;
                        views += smartSets;
                        break;

                    case "saved-views.json":
                        if (root.ValueKind == JsonValueKind.Array)
                            views += root.GetArrayLength();
                        break;

                    case "classification.directory.json":
                        if (root.ValueKind == JsonValueKind.Object
                            && root.TryGetProperty("savedViews", out var svEl)
                            && svEl.ValueKind == JsonValueKind.Array)
                            views += svEl.GetArrayLength();
                        break;

                    case "favorites.json":
                        if (root.ValueKind == JsonValueKind.Array)
                            favorites = root.GetArrayLength();
                        break;

                    case "groups.json":
                        if (root.ValueKind == JsonValueKind.Array)
                            groups = root.GetArrayLength();
                        break;

                    case "wallpaper-config.json":
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            if ((root.TryGetProperty("PresetsByWallpaper", out var pEl) || root.TryGetProperty("presetsByWallpaper", out pEl))
                                && pEl.ValueKind == JsonValueKind.Object)
                                presets += pEl.EnumerateObject().Count();
                        }
                        break;

                    case "wallpaper-fx.json":
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            if ((root.TryGetProperty("profilesByWallpaper", out var fxEl) || root.TryGetProperty("ProfilesByWallpaper", out fxEl))
                                && fxEl.ValueKind == JsonValueKind.Object)
                                presets += fxEl.EnumerateObject().Count();
                            if ((root.TryGetProperty("customFxRecipes", out var recEl) || root.TryGetProperty("CustomFxRecipes", out recEl))
                                && recEl.ValueKind == JsonValueKind.Array)
                                presets += recEl.GetArrayLength();
                        }
                        break;
                }
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine($"PersonalDataVaultService skipped malformed vault JSON ({key}): {ex.Message}");
            }
        }

        return new VaultItemCounts(
            collected.Count,
            totalPayloadBytes,
            tracked,
            sessions,
            totalActive,
            works,
            manual,
            overrides,
            sets,
            views,
            favorites,
            groups,
            presets,
            themePresets);
    }

    private static bool HasMeaningfulCounts(VaultItemCounts c) =>
        c.TrackedWallpaperCount > 0
        || c.UsageSessionCount > 0
        || c.RuleWorkCount > 0
        || c.ManualTagCount > 0
        || c.ThemeOverrideCount > 0
        || c.WallpaperSetCount > 0
        || c.SavedViewCount > 0
        || c.FavoriteCount > 0
        || c.GroupCount > 0
        || c.PresetWallpaperCount > 0
        || c.ThemePresetCount > 0;

    private static string ComputeProfileFingerprint(string profileRoot)
    {
        var sb = new StringBuilder(512);
        foreach (string rel in CuratedRelativeFiles)
        {
            string fullPath = Path.Combine(profileRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var info = new FileInfo(fullPath);
                if (info.Exists && info.Length > 0)
                {
                    sb.Append(rel).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static byte[] ReadBoundedBytes(string path, long maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes)
            throw new InvalidDataException($"File '{Path.GetFileName(path)}' exceeds {maxBytes} byte limit.");
        byte[] bytes = new byte[fs.Length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = fs.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) break;
            offset += read;
        }
        return offset == bytes.Length ? bytes : bytes[..offset];
    }

    private static void WriteAtomicBytes(string path, byte[] bytes, bool keepBackup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (keepBackup && File.Exists(path))
            {
                string backupPath = path + ".previous";
                try
                {
                    if (File.Exists(backupPath) && (File.GetAttributes(backupPath) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(backupPath, File.GetAttributes(backupPath) & ~FileAttributes.ReadOnly);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                File.Replace(temp, path, backupPath);
            }
            else
            {
                File.Move(temp, path, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private static void CopyAtomicFile(string sourcePath, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        string temp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(sourcePath, temp, overwrite: true);
            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string normalized = path.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal)) return "";
        return normalized;
    }

    private static string SanitizeTag(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var chars = raw.Trim().Where(c => !char.IsControl(c) && c != '/' && c != '\\').Take(48).ToArray();
        return chars.Length > 0 ? new string(chars) : fallback;
    }

    private static string GetAppVersionString()
    {
        try
        {
            var asm = typeof(PersonalDataVaultService).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return asm.GetName().Version?.ToString(3) ?? "1.3.0";
        }
        catch
        {
            return "1.3.0";
        }
    }
}
