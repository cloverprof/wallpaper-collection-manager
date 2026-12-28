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

public enum VaultImportMode
{
    Merge = 0,
    Replace = 1
}

internal sealed record VaultFileEntry(
    string RelativePath,
    string ZipEntryPath,
    long SizeBytes,
    string Sha256);

internal sealed record VaultItemCounts(
    int FileCount,
    long TotalPayloadBytes,
    int TrackedWallpaperCount,
    int UsageSessionCount,
    long TotalActiveScreenSeconds,
    int RuleWorkCount,
    int ManualTagCount,
    int ThemeOverrideCount,
    int WallpaperSetCount,
    int SavedViewCount,
    int FavoriteCount,
    int GroupCount,
    int PresetWallpaperCount,
    int ThemePresetCount = 0);

internal sealed record VaultManifest(
    int SchemaVersion,
    string AppVersion,
    DateTimeOffset CreatedUtc,
    string MachineTag,
    string? ProfileTag,
    List<VaultFileEntry> Files,
    VaultItemCounts Summary);

internal sealed record VaultInspectionResult(
    string ZipPath,
    long ArchiveSizeBytes,
    VaultManifest Manifest);

internal sealed record RecoverableBackupInfo(
    string BackupPath,
    VaultManifest Manifest,
    string SourceLabel);

internal sealed record VaultImportResult(
    string RollbackBackupPath,
    VaultImportMode Mode,
    int FilesWritten,
    int FilesMerged,
    VaultManifest ImportedManifest);

internal sealed record AutoBackupSnapshotInfo(
    string FilePath,
    string FileName,
    DateTimeOffset LastWriteUtc,
    long SizeBytes,
    bool IsLatest);

internal sealed record AutoBackupRunResult(
    bool Performed,
    string? LatestZipPath,
    string? DailyZipPath,
    bool ExternalMirrored,
    string? ExternalMirrorPath,
    string? SkipReason);

/// <summary>
/// 3-Layer Anti-Loss Personal Data Vault & Cross-PC Migration Service:
/// - Layer 1: Cross-install rolling daily + latest auto-mirror under %LOCALAPPDATA%\WallArchivist\AutoBackup\
/// - Layer 2: One-click export & cross-PC smart import (.wallarchivist-backup.zip) with SHA-256 verification,
///            strict ZipSlip protection, pre-import rollback snapshot, and semantic Merge / Replace modes.
/// - Layer 3: Optional external cloud-synced folder mirror (OneDrive / Quark / Nutstore / iCloud Drive).
/// Strictly curates portable personal JSON/state files and excludes heavy binary caches (theme-cache/*.jpg, logs, .tmp, Backups).
/// </summary>
public sealed class PersonalDataVaultService : IDisposable
{
    internal const string BackupExtension = ".wallarchivist-backup.zip";
    internal const string ManifestFileName = "vault-manifest.json";
    internal const string LatestAutoBackupFileName = "latest" + BackupExtension;
    internal const string DailyPrefix = "daily-";
    internal const string PayloadPrefix = "payload/";
    internal const int CurrentSchemaVersion = 1;
    internal const int DailyRetentionCount = 7;

    internal const int MaxZipEntries = 256;
    internal const long MaxZipFileBytes = 80L * 1024 * 1024;
    internal const long MaxSinglePayloadFileBytes = 8L * 1024 * 1024;
    internal const long MaxSinglePresetArtworkBytes = 12L * 1024 * 1024;
    internal const long MaxTotalUncompressedBytes = 80L * 1024 * 1024;

    internal static readonly JsonSerializerOptions VaultJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Curated allowlist of portable personal JSON/state files inside Library.
    /// Explicitly excludes heavy binary caches (theme-cache/*.jpg), rebuildable scan caches,
    /// large read-only community catalogs, logs, .tmp/.previous/.last-good files, and Backups/.
    /// </summary>
    internal static readonly string[] CuratedRelativeFiles =
    [
        WallpaperUsageTracker.FileName,          // usage-stats.json
        "classification.rules.json",
        "classification.manual.json",
        "classification.overrides.json",
        ClassificationHistory.FileName,          // classification.history.json
        "classification.directory.json",
        "classification.workshop.json",
        "classification.community.meta.json",
        WallpaperThemeOverrideStore.FileName,    // wallpaper-theme-overrides.json
        ThemePresetStore.FileName,               // theme-presets.json
        AppearanceSettings.FileName,             // appearance.json
        SessionStateStore.FileName,              // session-state.json
        WallpaperSetStore.FileName,              // wallpaper-sets.json
        PinnedItemsStore.FileName,               // pinned-items.json
        "saved-views.json",
        "wallpaper-config.json",
        WallpaperFxStore.FileName,               // wallpaper-fx.json
        "workshop.json",
        "visual-style-index.json",
        "onboarding.json",
        OnboardingState.FileName,                // onboarding.state.json
        InteractiveTourState.FileName,           // tour.state.json
        BilibiliHarvestHistoryStore.FileName,    // bilibili-harvest-history.json
        BilibiliCandidatePreferencesStore.FileName, // bilibili-candidate-preferences.json
        WorkshopFilterPresetsStore.FileName,     // workshop-filter-presets.json
        WallpaperNamingPresetsStore.FileName,    // wallpaper-naming-presets.json
        WallpaperHdExportPreferencesStore.FileName, // hd-export-preferences.json
        WallpaperUsageHistoryStore.FileName,     // random-deck-history.json
        "language.txt",
        SimilarIgnoreStore.FileName,             // similar.ignored.json
        "favorites.json",
        "metadata.json",
        "categories.json",
        "groups.json",
        "playlists.json",
        "playlist_contents.json",
        "playback_config.json",
        "Review/queue.json"
    ];

    private static readonly HashSet<string> CuratedFileSet = new(CuratedRelativeFiles, StringComparer.OrdinalIgnoreCase);
    // Read-only bundled model assets formerly included in older Vault archives; accepted on inspect/restore and skipped on write.
    private static readonly HashSet<string> LegacyIgnoredPayloadFiles = new([LocalVisionModels.SceneryBankFile], StringComparer.OrdinalIgnoreCase);

    private readonly string _profileDirectory;
    private readonly string _autoBackupDirectory;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly int _minAutoBackupIntervalSeconds;
    private readonly SessionStateStore? _sessionStateStore;
    private readonly WallpaperUsageTracker? _usageTracker;
    private readonly object _autoGate = new();
    private readonly Timer _debounceTimer;

    private DateTimeOffset _lastAutoBackupUtc = DateTimeOffset.MinValue;
    private string? _lastAutoFingerprint;
    private bool _debouncePending;
    private bool _pendingAutoEnabled;
    private string? _pendingExtraFolder;
    private volatile bool _disposed;

    internal static string ResolveAutoBackupDirectory(
        string profileDirectory,
        bool hasExplicitProfileOverride,
        string localAppData) =>
        hasExplicitProfileOverride
            ? Path.Combine(Path.GetFullPath(profileDirectory), "AutoBackup")
            : Path.Combine(localAppData, AppIdentity.Name, "AutoBackup");

    internal static string DefaultAutoBackupDirectory => ResolveAutoBackupDirectory(
        LocalDataPaths.ProfileDirectory,
        LocalDataPaths.IsExplicitProfileOverride,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal string ProfileDirectory => _profileDirectory;
    internal string AutoBackupDirectory => _autoBackupDirectory;

    internal DateTimeOffset? LastAutoBackupUtc
    {
        get
        {
            lock (_autoGate)
                return _lastAutoBackupUtc == DateTimeOffset.MinValue ? null : _lastAutoBackupUtc;
        }
    }

    public PersonalDataVaultService(
        SessionStateStore? sessionStateStore = null,
        WallpaperUsageTracker? usageTracker = null)
        : this(
            LocalDataPaths.ProfileDirectory,
            DefaultAutoBackupDirectory,
            utcNow: null,
            minAutoBackupIntervalSeconds: 180,
            sessionStateStore: sessionStateStore,
            usageTracker: usageTracker) { }

    internal PersonalDataVaultService(
        string profileDirectory,
        string? autoBackupDirectory = null,
        Func<DateTimeOffset>? utcNow = null,
        int minAutoBackupIntervalSeconds = 180,
        SessionStateStore? sessionStateStore = null,
        WallpaperUsageTracker? usageTracker = null)
    {
        _profileDirectory = Path.GetFullPath(profileDirectory);
        _autoBackupDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(autoBackupDirectory)
            ? ResolveAutoBackupDirectory(
                _profileDirectory,
                LocalDataPaths.IsExplicitProfileOverride,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            : autoBackupDirectory);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _minAutoBackupIntervalSeconds = Math.Max(0, minAutoBackupIntervalSeconds);
        _sessionStateStore = sessionStateStore;
        _usageTracker = usageTracker;
        _debounceTimer = new Timer(_ => ExecuteDebouncedBackup(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private bool IsSameProfileDirectory(string profileRoot) =>
        StringComparer.OrdinalIgnoreCase.Equals(
            Path.TrimEndingDirectorySeparator(_profileDirectory),
            Path.TrimEndingDirectorySeparator(profileRoot));

    private void FlushLiveStoresForProfile(string profileRoot)
    {
        if (_sessionStateStore is not null)
        {
            string? sessionDir = Path.GetDirectoryName(Path.GetFullPath(_sessionStateStore.FilePath));
            if (!string.IsNullOrEmpty(sessionDir)
                && StringComparer.OrdinalIgnoreCase.Equals(
                    Path.TrimEndingDirectorySeparator(sessionDir),
                    Path.TrimEndingDirectorySeparator(profileRoot)))
            {
                _sessionStateStore.Flush();
            }
        }

        if (_usageTracker is not null && IsSameProfileDirectory(profileRoot))
        {
            _usageTracker.Flush();
        }
    }

    private void ReloadLiveStoresForProfile(string profileRoot)
    {
        if (_usageTracker is not null && IsSameProfileDirectory(profileRoot))
        {
            _usageTracker.Reload();
        }
    }

    internal static bool IsCuratedPayloadFile(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        return !string.IsNullOrEmpty(normalized)
            && (CuratedFileSet.Contains(normalized) || ThemePresetStore.IsPresetArtworkRelativePath(normalized));
    }

    private static bool IsLegacyIgnoredPayloadFile(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        return !string.IsNullOrEmpty(normalized) && LegacyIgnoredPayloadFiles.Contains(normalized);
    }

    private static long MaxBytesForPayload(string normalizedRelativePath) =>
        ThemePresetStore.IsPresetArtworkRelativePath(normalizedRelativePath)
            ? MaxSinglePresetArtworkBytes
            : MaxSinglePayloadFileBytes;

    internal bool HasMeaningfulPersonalData(string? profileDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDir) ? _profileDirectory : profileDir;
        if (!Directory.Exists(dir)) return false;
        var counts = ComputeCountsFromDirectory(dir);
        return HasMeaningfulCounts(counts);
    }

    internal VaultManifest ExportBackupPackage(string profileDir, string outputZipPath, string? machineTag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);

        string sourceRoot = Path.GetFullPath(profileDir);
        string targetZip = Path.GetFullPath(outputZipPath);
        string? targetDir = Path.GetDirectoryName(targetZip);
        if (string.IsNullOrEmpty(targetDir))
            throw new InvalidDataException("Invalid output backup path.");

        // Guard against exporting over any live curated personal file
        foreach (string rel in CuratedRelativeFiles)
        {
            string livePath = Path.GetFullPath(Path.Combine(sourceRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (StringComparer.OrdinalIgnoreCase.Equals(targetZip, livePath))
                throw new InvalidDataException("Backup output path cannot overwrite a live profile data file.");
        }

        FlushLiveStoresForProfile(sourceRoot);
        var collected = CollectCuratedFiles(sourceRoot);
        var entries = new List<VaultFileEntry>(collected.Count);
        long totalPayloadBytes = 0;

        foreach (var item in collected)
        {
            totalPayloadBytes += item.Bytes.Length;
            if (totalPayloadBytes > MaxTotalUncompressedBytes)
                throw new InvalidDataException("Personal data payload exceeds maximum archive size limit.");

            string sha256 = Convert.ToHexString(SHA256.HashData(item.Bytes));
            entries.Add(new VaultFileEntry(
                item.RelativePath,
                PayloadPrefix + item.RelativePath,
                item.Bytes.Length,
                sha256));
        }

        var summary = ComputeCountsFromPayload(collected, totalPayloadBytes);
        var now = _utcNow();
        var manifest = new VaultManifest(
            SchemaVersion: CurrentSchemaVersion,
            AppVersion: GetAppVersionString(),
            CreatedUtc: now,
            MachineTag: SanitizeTag(machineTag ?? Environment.MachineName, "UNKNOWN"),
            ProfileTag: SanitizeTag(Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceRoot)), "Library"),
            Files: entries,
            Summary: summary);

        Directory.CreateDirectory(targetDir);
        string tempZip = $"{targetZip}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                manifestEntry.LastWriteTime = now;
                using (var ms = manifestEntry.Open())
                {
                    JsonSerializer.Serialize(ms, manifest, AppStoresJsonContext.Vault.VaultManifest);
                }

                for (int i = 0; i < collected.Count; i++)
                {
                    var item = collected[i];
                    var zipEntry = archive.CreateEntry(entries[i].ZipEntryPath, CompressionLevel.Optimal);
                    zipEntry.LastWriteTime = item.LastWriteUtc;
                    using var entryStream = zipEntry.Open();
                    entryStream.Write(item.Bytes, 0, item.Bytes.Length);
                }
            }

            File.Move(tempZip, targetZip, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }
        }

        return manifest;
    }

    internal VaultInspectionResult InspectBackupPackage(string zipPath)
    {
        var (archiveBytes, manifest, _) = ReadAndVerifyPackage(zipPath);
        return new VaultInspectionResult(Path.GetFullPath(zipPath), archiveBytes, manifest);
    }

    internal bool TryInspectBackupPackage(string zipPath, out VaultInspectionResult? result, out string? error)
    {
        result = null;
        error = null;
        try
        {
            result = InspectBackupPackage(zipPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    internal VaultImportResult ImportBackupPackage(string zipPath, string profileDir, VaultImportMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDir);

        string targetProfile = Path.GetFullPath(profileDir);
        Directory.CreateDirectory(targetProfile);

        // 1. Strictly inspect & verify checksums + ZipSlip before touching anything in targetProfile.
        var (_, manifest, verifiedPayloads) = ReadAndVerifyPackage(zipPath);

        // Serialize import with debounced/manual auto-backups so a concurrent timer tick can neither
        // flush stale pre-import memory over restored files nor snapshot a half-replaced profile.
        lock (_autoGate)
        {
            _debouncePending = false;
            if (!_disposed)
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);

            // 2. Flush any debounced live stores for targetProfile before creating rollback snapshot & merging.
            FlushLiveStoresForProfile(targetProfile);

            // 3. ALWAYS snapshot current profile to a rollback archive first!
            string backupsDir = Path.Combine(targetProfile, "Backups");
            Directory.CreateDirectory(backupsDir);
            var now = _utcNow();
            string rollbackPath = Path.Combine(
                backupsDir,
                $"pre-import-rollback-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{BackupExtension}");
            _ = ExportBackupPackage(targetProfile, rollbackPath);

            int filesWritten = 0;
            int filesMerged = 0;

            try
            {
                if (mode == VaultImportMode.Replace)
                {
                    var importedSet = new HashSet<string>(verifiedPayloads.Keys, StringComparer.OrdinalIgnoreCase);

                    foreach (var (relPath, bytes) in verifiedPayloads)
                    {
                        string destPath = ResolveSafeTargetPath(targetProfile, relPath);
                        WriteAtomicBytes(destPath, bytes, keepBackup: true);
                        filesWritten++;
                    }

                    // Clear stale curated files that were not present in the replacement backup
                    foreach (string curated in CuratedRelativeFiles)
                    {
                        if (importedSet.Contains(curated)) continue;
                        string stalePath = ResolveSafeTargetPath(targetProfile, curated);
                        if (File.Exists(stalePath))
                        {
                            try { File.Delete(stalePath); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                Debug.WriteLine($"Could not remove stale file {stalePath} during replace: {ex.Message}");
                            }
                        }
                    }
                    CleanupStalePresetArtwork(targetProfile, importedSet);
                }
                else
                {
                    // Smart Cross-PC Merge mode
                    foreach (var (relPath, importedBytes) in verifiedPayloads)
                    {
                        string destPath = ResolveSafeTargetPath(targetProfile, relPath);
                        if (!File.Exists(destPath))
                        {
                            WriteAtomicBytes(destPath, importedBytes, keepBackup: false);
                            filesWritten++;
                            continue;
                        }

                        if (ThemePresetStore.IsPresetArtworkRelativePath(relPath))
                            continue; // Immutable 32-hex artwork ID already exists locally.

                        byte[] localBytes = ReadBoundedBytes(destPath, MaxBytesForPayload(relPath));
                        byte[] mergedBytes = MergeSinglePayloadFile(relPath, localBytes, importedBytes);
                        WriteAtomicBytes(destPath, mergedBytes, keepBackup: true);
                        filesMerged++;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                TryRestoreFromRollbackArchive(rollbackPath, targetProfile);
                ReloadLiveStoresForProfile(targetProfile);
                throw;
            }

            // Reload in-memory usage tracker BEFORE releasing _autoGate so any subsequent auto-backup
            // flushes the restored state instead of clobbering disk with pre-import memory.
            ReloadLiveStoresForProfile(targetProfile);
            _lastAutoFingerprint = null;

            return new VaultImportResult(rollbackPath, mode, filesWritten, filesMerged, manifest);
        }
    }

    private void TryRestoreFromRollbackArchive(string rollbackZipPath, string targetProfile)
    {
        try
        {
            var (_, _, rollbackPayloads) = ReadAndVerifyPackage(rollbackZipPath);
            var restoredSet = new HashSet<string>(rollbackPayloads.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var (relPath, bytes) in rollbackPayloads)
            {
                string destPath = ResolveSafeTargetPath(targetProfile, relPath);
                WriteAtomicBytes(destPath, bytes, keepBackup: false);
            }

            foreach (string curated in CuratedRelativeFiles)
            {
                if (restoredSet.Contains(curated)) continue;
                string extraPath = ResolveSafeTargetPath(targetProfile, curated);
                if (File.Exists(extraPath))
                {
                    try { File.Delete(extraPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Debug.WriteLine($"Rollback cleanup warning for {extraPath}: {ex.Message}");
                    }
                }
            }
            CleanupStalePresetArtwork(targetProfile, restoredSet);
        }
        catch (Exception rollbackEx) when (rollbackEx is not OutOfMemoryException)
        {
            Debug.WriteLine($"Automatic vault rollback from {rollbackZipPath} failed: {rollbackEx.Message}");
        }
    }

    internal void RequestDebouncedAutoBackup(bool enabled, string? extraBackupFolder, int debounceMs = 15_000)
    {
        if (_disposed || !enabled) return;
        lock (_autoGate)
        {
            if (_disposed) return;
            _debouncePending = true;
            _pendingAutoEnabled = enabled;
            _pendingExtraFolder = extraBackupFolder;
            _debounceTimer.Change(Math.Max(250, debounceMs), Timeout.Infinite);
        }
    }

    internal AutoBackupRunResult RunAutoBackup(
        bool enabled = true,
        string? extraBackupFolder = null,
        bool force = false,
        bool allowEmptyProfile = false,
        bool ignoreInterval = false)
    {
        lock (_autoGate)
        {
            return RunAutoBackupLocked(enabled, extraBackupFolder, force, allowEmptyProfile, ignoreInterval);
        }
    }

    private AutoBackupRunResult RunAutoBackupLocked(
        bool enabled,
        string? extraBackupFolder,
        bool force,
        bool allowEmptyProfile,
        bool ignoreInterval)
    {
        if (!enabled)
            return new AutoBackupRunResult(false, null, null, false, null, "Auto-backup disabled.");

        if (!Directory.Exists(_profileDirectory))
            return new AutoBackupRunResult(false, null, null, false, null, "Profile directory does not exist.");

        var now = _utcNow();
        if (!force && !ignoreInterval && _lastAutoBackupUtc != DateTimeOffset.MinValue
            && (now - _lastAutoBackupUtc).TotalSeconds < _minAutoBackupIntervalSeconds)
        {
            return new AutoBackupRunResult(false, null, null, false, null, "Debounced.");
        }

        FlushLiveStoresForProfile(_profileDirectory);

        bool hasData = HasMeaningfulPersonalData(_profileDirectory);
        string latestPath = Path.Combine(_autoBackupDirectory, LatestAutoBackupFileName);

        // Anti-clobber guard: never overwrite an existing rich auto-backup with a fresh/empty install!
        if (!hasData && !allowEmptyProfile)
        {
            return new AutoBackupRunResult(false, null, null, false, null, "Profile has no personal data yet.");
        }

        string fingerprint = ComputeProfileFingerprint(_profileDirectory);
        if (!force && string.Equals(fingerprint, _lastAutoFingerprint, StringComparison.Ordinal) && File.Exists(latestPath))
        {
            bool extOk = false;
            string? extPath = null;
            if (!string.IsNullOrWhiteSpace(extraBackupFolder))
            {
                string expectedExternal = Path.Combine(extraBackupFolder.Trim(), LatestAutoBackupFileName);
                if (!File.Exists(expectedExternal))
                    extOk = MirrorToExternalFolder(latestPath, extraBackupFolder, out extPath);
            }
            return new AutoBackupRunResult(false, latestPath, null, extOk, extPath, "No changes since last snapshot.");
        }

        try
        {
            Directory.CreateDirectory(_autoBackupDirectory);
            string dailyName = $"{DailyPrefix}{now:yyyyMMdd}{BackupExtension}";
            string dailyPath = Path.Combine(_autoBackupDirectory, dailyName);

            _ = ExportBackupPackage(_profileDirectory, latestPath);
            CopyAtomicFile(latestPath, dailyPath);
            PruneDailySnapshotsLocked();

            _lastAutoBackupUtc = now;
            _lastAutoFingerprint = fingerprint;

            bool mirrored = MirrorToExternalFolder(latestPath, extraBackupFolder, out string? externalPath);
            return new AutoBackupRunResult(true, latestPath, dailyPath, mirrored, externalPath, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Debug.WriteLine($"Layer 1 auto-backup failed safely: {ex.Message}");
            return new AutoBackupRunResult(false, null, null, false, null, ex.Message);
        }
    }

    internal bool MirrorToExternalFolder(string sourceZipPath, string? extraBackupFolder, out string? destinationPath)
    {
        destinationPath = null;
        if (string.IsNullOrWhiteSpace(extraBackupFolder) || !File.Exists(sourceZipPath))
            return false;

        try
        {
            string trimmed = extraBackupFolder.Trim();
            if (trimmed.Length > 512 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return false;

            string fullDir = Path.GetFullPath(trimmed);
            string? root = Path.GetPathRoot(fullDir);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
                return false; // Drive/share offline — fail safely without throwing.

            Directory.CreateDirectory(fullDir);
            string target = Path.Combine(fullDir, LatestAutoBackupFileName);
            CopyAtomicFile(sourceZipPath, target);
            destinationPath = target;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            Debug.WriteLine($"Layer 3 external mirror skipped ({extraBackupFolder}): {ex.Message}");
            return false;
        }
    }

    internal AutoBackupRunResult SyncExternalMirrorNow(string? extraBackupFolder)
    {
        if (string.IsNullOrWhiteSpace(extraBackupFolder))
            return new AutoBackupRunResult(false, null, null, false, null, "No external sync folder configured.");

        return RunAutoBackup(enabled: true, extraBackupFolder: extraBackupFolder, force: true, allowEmptyProfile: false);
    }

    /// <summary>
    /// Detects when the current profile appears fresh/empty while Layer 1 AutoBackup holds valid personal data,
    /// returning manifest details so the UI can offer a 1-click restore banner.
    /// </summary>
    internal RecoverableBackupInfo? DetectRecoverableBackup(string? profileDir = null)
    {
        string targetProfile = string.IsNullOrWhiteSpace(profileDir) ? _profileDirectory : profileDir;
        if (HasMeaningfulPersonalData(targetProfile))
            return null;

        if (!Directory.Exists(_autoBackupDirectory))
            return null;

        var candidates = new List<(string Path, string Label)>();
        string latestPath = Path.Combine(_autoBackupDirectory, LatestAutoBackupFileName);
        if (File.Exists(latestPath))
            candidates.Add((latestPath, "AutoBackup (latest)"));

        try
        {
            foreach (string daily in Directory.EnumerateFiles(_autoBackupDirectory, $"{DailyPrefix}*{BackupExtension}")
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add((daily, $"AutoBackup ({Path.GetFileName(daily)})"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not enumerate auto-backups: {ex.Message}");
        }

        foreach (var (candidatePath, label) in candidates)
        {
            if (TryInspectBackupPackage(candidatePath, out var inspection, out _)
                && inspection is not null
                && HasMeaningfulCounts(inspection.Manifest.Summary))
            {
                return new RecoverableBackupInfo(inspection.ZipPath, inspection.Manifest, label);
            }
        }

        return null;
    }

    internal IReadOnlyList<AutoBackupSnapshotInfo> ListAutoBackupSnapshots()
    {
        if (!Directory.Exists(_autoBackupDirectory)) return [];
        try
        {
            var results = new List<AutoBackupSnapshotInfo>();
            foreach (string file in Directory.EnumerateFiles(_autoBackupDirectory, "*" + BackupExtension))
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length == 0) continue;
                bool isLatest = StringComparer.OrdinalIgnoreCase.Equals(info.Name, LatestAutoBackupFileName);
                results.Add(new AutoBackupSnapshotInfo(
                    info.FullName,
                    info.Name,
                    new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc)),
                    info.Length,
                    isLatest));
            }
            return results
                .OrderByDescending(s => s.IsLatest)
                .ThenByDescending(s => s.LastWriteUtc)
                .ThenByDescending(s => s.FileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal IReadOnlyList<AutoBackupSnapshotInfo> ListRollbackSnapshots(string? profileDir = null)
    {
        string backupsDir = Path.Combine(string.IsNullOrWhiteSpace(profileDir) ? _profileDirectory : profileDir, "Backups");
        if (!Directory.Exists(backupsDir)) return [];
        try
        {
            return Directory.EnumerateFiles(backupsDir, "pre-import-rollback-*" + BackupExtension)
                .Select(f => new FileInfo(f))
                .Where(info => info.Exists && info.Length > 0)
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Select(info => new AutoBackupSnapshotInfo(
                    info.FullName,
                    info.Name,
                    new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc)),
                    info.Length,
                    IsLatest: false))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        lock (_autoGate)
        {
            if (_disposed) return;
            _disposed = true;
            _debouncePending = false;
            _debounceTimer.Dispose();
        }
    }

    private void ExecuteDebouncedBackup()
    {
        if (_disposed) return;
        lock (_autoGate)
        {
            if (_disposed || !_debouncePending) return;
            _debouncePending = false;
            _ = RunAutoBackupLocked(_pendingAutoEnabled, _pendingExtraFolder, force: false, allowEmptyProfile: false, ignoreInterval: false);
        }
    }

    private void PruneDailySnapshotsLocked()
    {
        try
        {
            var dailyFiles = Directory.EnumerateFiles(_autoBackupDirectory, $"{DailyPrefix}*{BackupExtension}")
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            for (int i = DailyRetentionCount; i < dailyFiles.Length; i++)
            {
                try { File.Delete(dailyFiles[i]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"Could not prune old snapshot {dailyFiles[i]}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Daily snapshot pruning warning: {ex.Message}");
        }
    }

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

    private static byte[] MergeSinglePayloadFile(string relativePath, byte[] localBytes, byte[] importedBytes)
    {
        string key = NormalizeRelativePath(relativePath).ToLowerInvariant();
        try
        {
            return key switch
            {
                "usage-stats.json" => MergeUsageStats(localBytes, importedBytes),
                "wallpaper-theme-overrides.json" => MergeThemeOverrides(localBytes, importedBytes),
                "theme-presets.json" => ThemePresetStore.MergeJsonBytes(localBytes, importedBytes),
                "wallpaper-sets.json" => MergeWallpaperSets(localBytes, importedBytes),
                PinnedItemsStore.FileName => PinnedItemsStore.MergeJsonBytes(localBytes, importedBytes),
                "saved-views.json" => MergeSavedViewsFile(localBytes, importedBytes),
                "classification.directory.json" => MergeDirectorySettings(localBytes, importedBytes),
                "classification.rules.json" => MergeClassificationRules(localBytes, importedBytes),
                "classification.manual.json" or "classification.overrides.json" => MergeTagOverrides(localBytes, importedBytes),
                "wallpaper-config.json" => MergeWallpaperConfig(localBytes, importedBytes),
                "wallpaper-fx.json" => WallpaperFxStore.MergeJsonBytes(localBytes, importedBytes),
                "favorites.json" or "groups.json" or "playlists.json" => MergeStringArrayJson(localBytes, importedBytes),
                "playlist_contents.json" => MergePlaylistContentsJson(localBytes, importedBytes),
                "classification.workshop.json" => MergeWorkshopCacheJson(localBytes, importedBytes),
                "visual-style-index.json" => VisualStyleIndex.MergeJsonBytes(localBytes, importedBytes),
                "metadata.json" => MergeMetadataJson(localBytes, importedBytes),
                "categories.json" or "classification.history.json" =>
                    MergeJsonObjectUnion(localBytes, importedBytes),
                "appearance.json" => MergeAppearanceJson(localBytes, importedBytes),
                "session-state.json" => MergeSessionStateJson(localBytes, importedBytes),
                "tour.state.json" => MergeTourStateJson(localBytes, importedBytes),
                "bilibili-harvest-history.json" => MergeBilibiliHarvestHistoryJson(localBytes, importedBytes),
                BilibiliCandidatePreferencesStore.FileName => BilibiliCandidatePresetCatalog.MergeJsonBytes(localBytes, importedBytes),
                WorkshopFilterPresetsStore.FileName => WorkshopFilterPresetsStore.MergeJsonBytes(localBytes, importedBytes),
                WallpaperNamingPresetsStore.FileName => WallpaperNamingPresetsStore.MergeJsonBytes(localBytes, importedBytes),
                WallpaperHdExportPreferencesStore.FileName => WallpaperHdExportPreferencesStore.MergeJsonBytes(localBytes, importedBytes),
                "random-deck-history.json" => MergeRandomDeckHistoryJson(localBytes, importedBytes),
                "language.txt" => MergeLanguagePreferenceText(localBytes, importedBytes),
                _ => localBytes.Length > 0 ? localBytes : importedBytes
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            Debug.WriteLine($"Smart merge fallback for {relativePath}: {ex.Message}");
            return localBytes.Length > 0 ? localBytes : importedBytes;
        }
    }

    private static byte[] MergeUsageStats(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.PersistedUsageState) ?? new();
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.PersistedUsageState) ?? new();
        var merged = WallpaperUsageTracker.MergePersistedStates(local, imported);
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.WebIndented.PersistedUsageState);
    }

    private static byte[] MergeThemeOverrides(byte[] localBytes, byte[] importedBytes)
    {
        var localRaw = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride) ?? [];
        var importedRaw = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride) ?? [];
        var merged = WallpaperThemeOverrideStore.NormalizeMap(localRaw);
        var imported = WallpaperThemeOverrideStore.NormalizeMap(importedRaw);

        foreach (var (key, impVal) in imported)
        {
            if (!merged.TryGetValue(key, out var locVal))
            {
                merged[key] = impVal;
            }
            else if (impVal.UpdatedUtc > locVal.UpdatedUtc)
            {
                merged[key] = impVal;
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride);
    }

    private static byte[] MergeWallpaperSets(byte[] localBytes, byte[] importedBytes) =>
        WallpaperSetStore.MergeDocumentsJson(localBytes, importedBytes);

    private static byte[] MergeSavedViewsFile(byte[] localBytes, byte[] importedBytes)
    {
        var localViews = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        var impViews = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        if (localViews is not null && impViews is not null)
        {
            var merged = SavedGalleryView.Normalize(localViews.Concat(impViews));
            return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.SavedGalleryViewArray);
        }
        return localBytes;
    }

    private static byte[] MergeDirectorySettings(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var normLocal = ClassificationStore.NormalizeDirectorySettings(local);
        var normImp = ClassificationStore.NormalizeDirectorySettings(imported);

        var groupings = new Dictionary<int, FacetKind>(normLocal.Groupings ?? []);
        foreach (var (depth, kind) in normImp.Groupings ?? [])
            groupings.TryAdd(depth, kind);

        var hidden = (normLocal.HiddenFolders ?? [])
            .Concat(normImp.HiddenFolders ?? [])
            .DistinctBy(h => h.Key)
            .ToArray();

        var covers = (normLocal.Covers ?? [])
            .Concat(normImp.Covers ?? [])
            .GroupBy(c => string.Join('|', c.Path.Select(k => $"{(int)k.Kind}:{k.Id}")), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();

        var savedViews = SavedGalleryView.Normalize((normLocal.SavedViews ?? []).Concat(normImp.SavedViews ?? []));
        var shortcut = normLocal.SceneryShortcut ?? normImp.SceneryShortcut;

        var merged = normLocal with
        {
            Groupings = groupings,
            HiddenFolders = hidden,
            Covers = covers,
            SceneryShortcut = shortcut,
            SavedViews = savedViews
        };
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.ClassificationDirectorySettings);
    }

    private static byte[] MergeClassificationRules(byte[] localBytes, byte[] importedBytes)
    {
        string localText = Encoding.UTF8.GetString(localBytes);
        string importedText = Encoding.UTF8.GetString(importedBytes);
        var localRules = ClassificationRules.Parse(localText);
        var (merged, _) = localRules.MergeWithPatch(importedText);
        return Encoding.UTF8.GetBytes(merged.ToJson());
    }

    private static byte[] MergeTagOverrides(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var merged = new Dictionary<string, WallpaperTagOverrides>(local, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, impVal) in imported)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || impVal is null) continue;
            if (!merged.TryGetValue(rawKey, out var locVal) || locVal is null)
            {
                merged[rawKey] = impVal;
                continue;
            }
            var added = (locVal.Added ?? []).Concat(impVal.Added ?? []).DistinctBy(t => t.Key).ToArray();
            var addedKeys = added.Select(t => t.Key).ToHashSet();
            var removed = (locVal.Removed ?? []).Concat(impVal.Removed ?? [])
                .Where(k => !addedKeys.Contains(k))
                .Distinct()
                .ToArray();
            merged[rawKey] = new WallpaperTagOverrides(added, removed);
        }
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
    }

    private static byte[] MergeWallpaperConfig(byte[] localBytes, byte[] importedBytes)
    {
        var localNode = JsonNode.Parse(localBytes) as JsonObject;
        var impNode = JsonNode.Parse(importedBytes) as JsonObject;
        if (localNode is null) return importedBytes;
        if (impNode is null) return localBytes;

        if (TryGetObjectProperty(impNode, "PresetsByWallpaper", out var impPresets, out string presetsKeyName) && impPresets is not null)
        {
            if (!TryGetObjectProperty(localNode, "PresetsByWallpaper", out var locPresets, out _) || locPresets is null)
            {
                localNode[presetsKeyName] = impPresets.DeepClone();
            }
            else
            {
                foreach (var (wpKey, impListNode) in impPresets)
                {
                    if (impListNode is not JsonArray impList) continue;
                    string? matchedLocWpKey = locPresets.Select(kv => kv.Key)
                        .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, wpKey));
                    if (matchedLocWpKey is null || locPresets[matchedLocWpKey] is not JsonArray locList)
                    {
                        locPresets[wpKey] = impList.DeepClone();
                        continue;
                    }
                    var existingByName = new Dictionary<string, (int Index, DateTimeOffset UpdatedAt)>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < locList.Count; i++)
                    {
                        if (locList[i] is JsonObject obj && TryGetStringProperty(obj, "Name") is { Length: > 0 } name)
                        {
                            DateTimeOffset updated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedAt"));
                            existingByName[name] = (i, updated);
                        }
                    }
                    foreach (var item in impList)
                    {
                        if (item is not JsonObject obj || TryGetStringProperty(obj, "Name") is not { Length: > 0 } name) continue;
                        DateTimeOffset impUpdated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedAt"));
                        if (existingByName.TryGetValue(name, out var existing))
                        {
                            if (impUpdated > existing.UpdatedAt)
                                locList[existing.Index] = obj.DeepClone();
                        }
                        else
                        {
                            existingByName[name] = (locList.Count, impUpdated);
                            locList.Add(obj.DeepClone());
                        }
                    }
                }
            }
        }

        if (TryGetObjectProperty(impNode, "CachedValues", out var impCached, out string cachedKeyName) && impCached is not null)
        {
            if (!TryGetObjectProperty(localNode, "CachedValues", out var locCached, out _) || locCached is null)
            {
                localNode[cachedKeyName] = impCached.DeepClone();
            }
            else
            {
                foreach (var (k, v) in impCached)
                {
                    bool exists = locCached.Any(kv => StringComparer.OrdinalIgnoreCase.Equals(kv.Key, k));
                    if (!exists && v is not null)
                        locCached[k] = v.DeepClone();
                }
            }
        }

        if (TryGetArrayProperty(impNode, "FilterRecipes", out var impRecipes, out string recipesKeyName) && impRecipes is not null)
        {
            if (!TryGetArrayProperty(localNode, "FilterRecipes", out var locRecipes, out _) || locRecipes is null)
            {
                localNode[recipesKeyName] = impRecipes.DeepClone();
            }
            else
            {
                static DateTimeOffset ReadRecipeUpdatedUtc(JsonObject obj)
                {
                    var updated = TryReadTimestamp(TryGetPropertyNode(obj, "UpdatedUtc"));
                    return updated != DateTimeOffset.MinValue
                        ? updated
                        : TryReadTimestamp(TryGetPropertyNode(obj, "CreatedUtc"));
                }

                var byId = new Dictionary<string, (int Index, DateTimeOffset UpdatedUtc)>(StringComparer.OrdinalIgnoreCase);
                var byName = new Dictionary<string, (int Index, DateTimeOffset UpdatedUtc)>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < locRecipes.Count; i++)
                {
                    if (locRecipes[i] is not JsonObject obj) continue;
                    DateTimeOffset updated = ReadRecipeUpdatedUtc(obj);
                    string? id = TryGetStringProperty(obj, "Id")?.Trim();
                    string? name = TryGetStringProperty(obj, "Name")?.Trim();
                    if (!string.IsNullOrEmpty(id)) byId[id] = (i, updated);
                    if (!string.IsNullOrEmpty(name)) byName[name] = (i, updated);
                }

                foreach (var item in impRecipes)
                {
                    if (item is not JsonObject obj) continue;
                    string? id = TryGetStringProperty(obj, "Id")?.Trim();
                    string? name = TryGetStringProperty(obj, "Name")?.Trim();
                    if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name)) continue;

                    DateTimeOffset impUpdated = ReadRecipeUpdatedUtc(obj);
                    (int Index, DateTimeOffset UpdatedUtc) existing = default;
                    bool matched = (!string.IsNullOrEmpty(id) && byId.TryGetValue(id, out existing))
                        || (!string.IsNullOrEmpty(name) && byName.TryGetValue(name, out existing));

                    if (matched)
                    {
                        if (impUpdated > existing.UpdatedUtc)
                        {
                            locRecipes[existing.Index] = obj.DeepClone();
                            if (!string.IsNullOrEmpty(id)) byId[id] = (existing.Index, impUpdated);
                            if (!string.IsNullOrEmpty(name)) byName[name] = (existing.Index, impUpdated);
                        }
                    }
                    else
                    {
                        int idx = locRecipes.Count;
                        locRecipes.Add(obj.DeepClone());
                        if (!string.IsNullOrEmpty(id)) byId[id] = (idx, impUpdated);
                        if (!string.IsNullOrEmpty(name)) byName[name] = (idx, impUpdated);
                    }
                }
            }
        }

        return Encoding.UTF8.GetBytes(localNode.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static bool TryGetArrayProperty(JsonObject parent, string targetName, out JsonArray? value, out string actualKey)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
            {
                actualKey = kv.Key;
                value = kv.Value as JsonArray;
                return value is not null;
            }
        }
        actualKey = targetName;
        value = null;
        return false;
    }

    private static bool TryGetObjectProperty(JsonObject parent, string targetName, out JsonObject? value, out string actualKey)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
            {
                actualKey = kv.Key;
                value = kv.Value as JsonObject;
                return value is not null;
            }
        }
        actualKey = targetName;
        value = null;
        return false;
    }

    private static JsonNode? TryGetPropertyNode(JsonObject parent, string targetName)
    {
        foreach (var kv in parent)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
                return kv.Value;
        }
        return null;
    }

    private static string? TryGetStringProperty(JsonObject parent, string targetName)
    {
        var node = TryGetPropertyNode(parent, targetName);
        if (node is null) return null;
        try { return node.GetValue<string>(); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException) { return null; }
    }

    private static byte[] MergePlaylistContentsJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(localBytes) as JsonObject;
        var imported = JsonNode.Parse(importedBytes) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (playlistName, impNode) in imported)
        {
            if (string.IsNullOrWhiteSpace(playlistName) || impNode is not JsonArray impItems)
                continue;

            string? existingKey = local.Select(kv => kv.Key)
                .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, playlistName));

            if (existingKey is null || local[existingKey] is not JsonArray locItems)
            {
                local[playlistName] = impItems.DeepClone();
                continue;
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in locItems)
            {
                if (TryGetPlaylistEntryCanonicalKey(item) is { Length: > 0 } k)
                    seenKeys.Add(k);
            }

            foreach (var item in impItems)
            {
                if (item is null) continue;
                string? k = TryGetPlaylistEntryCanonicalKey(item);
                if (k is null || seenKeys.Add(k))
                    locItems.Add(item.DeepClone());
            }
        }

        return Encoding.UTF8.GetBytes(local.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? TryGetPlaylistEntryCanonicalKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        string? workshopId = TryGetStringProperty(obj, "WorkshopId");
        if (!string.IsNullOrWhiteSpace(workshopId))
            return WallpaperUsageKey.Normalize($"workshop:{workshopId.Trim()}") ?? $"workshop:{workshopId.Trim()}";

        string? projectPath = TryGetStringProperty(obj, "ProjectJsonPath");
        if (!string.IsNullOrWhiteSpace(projectPath))
            return WallpaperUsageKey.Normalize(projectPath) ?? projectPath.Trim();

        string? title = TryGetStringProperty(obj, "Title");
        return string.IsNullOrWhiteSpace(title) ? null : title.Trim();
    }

    private static byte[] MergeWorkshopCacheJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.WorkshopCache);
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.WorkshopCache);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var mergedItems = new Dictionary<string, WorkshopItemMetadata>(local.Items ?? [], StringComparer.Ordinal);
        foreach (var (id, impMeta) in imported.Items ?? [])
        {
            if (string.IsNullOrWhiteSpace(id) || impMeta is null) continue;
            if (!mergedItems.TryGetValue(id, out var locMeta) || locMeta is null || impMeta.CheckedAt > locMeta.CheckedAt)
                mergedItems[id] = impMeta;
        }

        var mergedNames = new Dictionary<string, string>(local.Names ?? [], StringComparer.Ordinal);
        foreach (var (authorId, name) in imported.Names ?? [])
        {
            if (string.IsNullOrWhiteSpace(authorId) || string.IsNullOrWhiteSpace(name)) continue;
            if (!mergedNames.TryGetValue(authorId, out var existing) || string.IsNullOrWhiteSpace(existing))
                mergedNames[authorId] = name;
        }

        var merged = new WorkshopCache { Items = mergedItems, Names = mergedNames };
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.WorkshopCache);
    }

    private static byte[] MergeStringArrayJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.ListString) ?? [];
        var imported = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.ListString) ?? [];
        var merged = local.Concat(imported)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.ListString);
    }

    private static byte[] MergeJsonObjectUnion(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(localBytes) as JsonObject;
        var imported = JsonNode.Parse(importedBytes) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (k, v) in imported)
        {
            if (v is null) continue;
            if (!local.ContainsKey(k) || local[k] is null)
                local[k] = v.DeepClone();
        }
        return Encoding.UTF8.GetBytes(local.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static byte[] MergeMetadataJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonNode.Parse(StripUtf8Bom(localBytes)) as JsonObject;
        var imported = JsonNode.Parse(StripUtf8Bom(importedBytes)) as JsonObject;
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (impKey, impNode) in imported)
        {
            if (impNode is null) continue;
            string? existingKey = local.Select(kv => kv.Key)
                .FirstOrDefault(k => StringComparer.OrdinalIgnoreCase.Equals(k, impKey));

            if (existingKey is null || local[existingKey] is null)
            {
                local[impKey] = impNode.DeepClone();
                continue;
            }

            if (local[existingKey] is not JsonObject locObj || impNode is not JsonObject impObj)
                continue;

            MergeMetadataEntryFields(locObj, impObj);
        }

        return Encoding.UTF8.GetBytes(local.ToJsonString(ClassificationRules.JsonOptions));
    }

    private static void MergeMetadataEntryFields(JsonObject local, JsonObject imported)
    {
        static bool TryFindProp(JsonObject obj, string targetName, out string? actualKey, out JsonNode? value)
        {
            foreach (var kv in obj)
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key, targetName))
                {
                    actualKey = kv.Key;
                    value = kv.Value;
                    return true;
                }
            }
            actualKey = null;
            value = null;
            return false;
        }

        static string? ReadString(JsonNode? node)
        {
            if (node is not JsonValue val) return null;
            return val.TryGetValue<string>(out var s) ? s : null;
        }

        static bool HasEffectiveRefinedRating(JsonObject obj, out string? ratingText)
        {
            ratingText = null;
            if (TryFindProp(obj, "RefinedRating", out _, out var rNode) && rNode is not null)
            {
                string? s = ReadString(rNode);
                if (!string.IsNullOrWhiteSpace(s) && !string.Equals(s, "Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    ratingText = s;
                    return true;
                }
                if (rNode is JsonValue rv && rv.TryGetValue<int>(out int num) && num > 0 && Enum.IsDefined((ArchiveRating)num))
                {
                    ratingText = ((ArchiveRating)num).ToString();
                    return true;
                }
            }
            return false;
        }

        static bool IsTrueBool(JsonObject obj, string propName) =>
            TryFindProp(obj, propName, out _, out var bNode)
            && bNode is JsonValue bv
            && bv.TryGetValue<bool>(out bool b)
            && b;

        bool locHasRefined = HasEffectiveRefinedRating(local, out string? locRatingText);
        bool locLegacyR18 = IsTrueBool(local, "IsR18");
        bool impHasRefined = HasEffectiveRefinedRating(imported, out string? impRatingText);
        bool impLegacyR18 = IsTrueBool(imported, "IsR18");

        if (!locHasRefined && !locLegacyR18)
        {
            if (impHasRefined && TryFindProp(imported, "RefinedRating", out var impRatingKey, out var impRatingNode) && impRatingNode is not null)
            {
                TryFindProp(local, "RefinedRating", out var locRatingKey, out _);
                local[locRatingKey ?? impRatingKey!] = impRatingNode.DeepClone();
                if (TryFindProp(imported, "RatingSource", out var impSrcKey, out var impSrcNode) && impSrcNode is not null)
                {
                    TryFindProp(local, "RatingSource", out var locSrcKey, out _);
                    local[locSrcKey ?? impSrcKey!] = impSrcNode.DeepClone();
                }
                if (TryFindProp(local, "IsR18", out var locIsR18Key, out _) && locIsR18Key is not null)
                    local[locIsR18Key] = false;
            }
            else if (impLegacyR18 && TryFindProp(imported, "IsR18", out var impIsR18Key, out _))
            {
                TryFindProp(local, "IsR18", out var locIsR18Key, out _);
                local[locIsR18Key ?? impIsR18Key!] = true;
            }
        }
        else if (locHasRefined && impHasRefined
            && string.Equals(locRatingText, impRatingText, StringComparison.OrdinalIgnoreCase)
            && (!TryFindProp(local, "RatingSource", out var locSrcKey2, out var locSrcVal2) || locSrcVal2 is null)
            && TryFindProp(imported, "RatingSource", out var impSrcKey2, out var impSrcVal2) && impSrcVal2 is not null)
        {
            local[locSrcKey2 ?? impSrcKey2!] = impSrcVal2.DeepClone();
        }

        // Preserve local Alias / explicit empty DisplayNameOverride (which intentionally restores original title).
        bool locHasAlias = TryFindProp(local, "Alias", out _, out var locAliasNode)
            && !string.IsNullOrWhiteSpace(ReadString(locAliasNode));
        bool locHasOverride = TryFindProp(local, "DisplayNameOverride", out _, out var locOvrNode)
            && locOvrNode is not null;
        if (!locHasAlias && !locHasOverride)
        {
            if (TryFindProp(imported, "Alias", out var impAliasKey, out var impAliasNode)
                && !string.IsNullOrWhiteSpace(ReadString(impAliasNode)))
            {
                TryFindProp(local, "Alias", out var locAliasKey, out _);
                local[locAliasKey ?? impAliasKey!] = impAliasNode!.DeepClone();
            }
            if (TryFindProp(imported, "DisplayNameOverride", out var impOvrKey, out var impOvrNode)
                && impOvrNode is not null)
            {
                TryFindProp(local, "DisplayNameOverride", out var locOvrKey, out _);
                local[locOvrKey ?? impOvrKey!] = impOvrNode.DeepClone();
            }
        }

        bool locHasGroups = TryFindProp(local, "Groups", out var locGroupsKey, out var locGroupsNode)
            && locGroupsNode is JsonArray { Count: > 0 };
        if (!locHasGroups
            && TryFindProp(imported, "Groups", out var impGroupsKey, out var impGroupsNode)
            && impGroupsNode is JsonArray { Count: > 0 })
        {
            local[locGroupsKey ?? impGroupsKey!] = impGroupsNode.DeepClone();
        }

        foreach (var (impField, impFieldVal) in imported)
        {
            if (impFieldVal is null) continue;
            if (StringComparer.OrdinalIgnoreCase.Equals(impField, "RefinedRating")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "RatingSource")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "IsR18")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "Alias")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "DisplayNameOverride")
                || StringComparer.OrdinalIgnoreCase.Equals(impField, "Groups"))
                continue;

            if (!TryFindProp(local, impField, out var existingFieldKey, out var existingFieldVal) || existingFieldVal is null)
                local[existingFieldKey ?? impField] = impFieldVal.DeepClone();
        }
    }

    private static byte[] MergeAppearanceJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.AppearanceSettings)?.Normalize();
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.AppearanceSettings)?.Normalize();
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        // Preserve local visual preferences while adopting non-empty backup sync folder if local has none.
        var merged = local with
        {
            ExtraBackupFolder = string.IsNullOrWhiteSpace(local.ExtraBackupFolder) ? imported.ExtraBackupFolder : local.ExtraBackupFolder,
            UiSoundCustomFolder = string.IsNullOrWhiteSpace(local.UiSoundCustomFolder) ? imported.UiSoundCustomFolder : local.UiSoundCustomFolder
        };
        return JsonSerializer.SerializeToUtf8Bytes(merged.Normalize(), AppStoresJsonContext.WebIndented.AppearanceSettings);
    }

    private static byte[] MergeSessionStateJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(localBytes, AppStoresJsonContext.WebIndented.SessionState);
        if (local is { SchemaVersion: SessionState.CurrentSchemaVersion })
            return localBytes;
        var imported = JsonSerializer.Deserialize(importedBytes, AppStoresJsonContext.WebIndented.SessionState);
        if (imported is { SchemaVersion: SessionState.CurrentSchemaVersion })
            return JsonSerializer.SerializeToUtf8Bytes(imported.Normalize(), AppStoresJsonContext.WebIndented.SessionState);
        return localBytes.Length > 0 ? localBytes : importedBytes;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    private static byte[] MergeTourStateJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var mergedSeen = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (local.SeenTours is not null)
        {
            foreach (var (id, seenAt) in local.SeenTours)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    mergedSeen[id.Trim()] = seenAt;
            }
        }
        if (imported.SeenTours is not null)
        {
            foreach (var (id, seenAt) in imported.SeenTours)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                string key = id.Trim();
                if (!mergedSeen.TryGetValue(key, out var existing) || seenAt > existing)
                    mergedSeen[key] = seenAt;
            }
        }

        var merged = new InteractiveTourStateRecord(InteractiveTourState.CurrentVersion, mergedSeen);
        return JsonSerializer.SerializeToUtf8Bytes(merged, ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
    }

    internal sealed record BilibiliHarvestHistoryPayload(int Version, List<BilibiliCleanupHistoryEntry>? Entries);

    private static byte[] MergeBilibiliHarvestHistoryJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
        if (local?.Entries is null) return importedBytes;
        if (imported?.Entries is null) return localBytes;

        var dedup = new Dictionary<string, BilibiliCleanupHistoryEntry>(StringComparer.OrdinalIgnoreCase);
        void AddRange(IEnumerable<BilibiliCleanupHistoryEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry is null) continue;
                string key = $"{entry.Bvid}|{entry.SourceKind}|{entry.FavoriteMediaId?.ToString(CultureInfo.InvariantCulture) ?? ""}|{entry.TimestampUtc.ToUnixTimeSeconds()}|{entry.Action}";
                dedup.TryAdd(key, entry);
            }
        }

        AddRange(local.Entries);
        AddRange(imported.Entries);

        var mergedList = dedup.Values
            .OrderByDescending(e => e.TimestampUtc)
            .Take(2000)
            .ToList();
        var payload = new BilibiliHarvestHistoryPayload(Version: 1, Entries: mergedList);
        return JsonSerializer.SerializeToUtf8Bytes(payload, AppStoresJsonContext.WebIndented.BilibiliHarvestHistoryPayload);
    }

    internal sealed class RandomDeckHistoryPayload
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, WallpaperUsageEntry>? Entries { get; set; }
    }

    private static byte[] MergeRandomDeckHistoryJson(byte[] localBytes, byte[] importedBytes)
    {
        var local = JsonSerializer.Deserialize(StripUtf8Bom(localBytes), AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
        var imported = JsonSerializer.Deserialize(StripUtf8Bom(importedBytes), AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
        if (local?.Entries is null) return importedBytes;
        if (imported?.Entries is null) return localBytes;

        var merged = new Dictionary<string, WallpaperUsageEntry>(StringComparer.OrdinalIgnoreCase);
        void MergeEntries(Dictionary<string, WallpaperUsageEntry> source)
        {
            foreach (var (rawKey, entry) in source)
            {
                if (entry is null) continue;
                string key = WallpaperUsageHistoryStore.NormalizeKey(rawKey);
                if (key.Length == 0) continue;

                long last = Math.Max(0L, entry.LastAppliedUnixMs);
                int count = Math.Max(0, entry.ApplyCount);
                if (merged.TryGetValue(key, out var existing))
                {
                    existing.LastAppliedUnixMs = Math.Max(existing.LastAppliedUnixMs, last);
                    existing.ApplyCount = Math.Max(existing.ApplyCount, count);
                }
                else
                {
                    merged[key] = new WallpaperUsageEntry
                    {
                        LastAppliedUnixMs = last,
                        ApplyCount = count
                    };
                }
            }
        }

        MergeEntries(local.Entries);
        MergeEntries(imported.Entries);

        Dictionary<string, WallpaperUsageEntry> bounded = merged.Count <= 10_000
            ? merged
            : merged.OrderByDescending(kv => kv.Value.LastAppliedUnixMs)
                .Take(10_000)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        var payload = new RandomDeckHistoryPayload { Version = 1, Entries = bounded };
        return JsonSerializer.SerializeToUtf8Bytes(payload, AppStoresJsonContext.Vault.RandomDeckHistoryPayload);
    }

    private static byte[] MergeLanguagePreferenceText(byte[] localBytes, byte[] importedBytes)
    {
        static string? NormalizeLang(byte[] bytes)
        {
            if (bytes.Length == 0) return null;
            string text = Encoding.UTF8.GetString(StripUtf8Bom(bytes)).Trim();
            if (text.Equals("en-US", StringComparison.OrdinalIgnoreCase)) return "en-US";
            if (text.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            return null;
        }

        string? resolved = NormalizeLang(localBytes) ?? NormalizeLang(importedBytes);
        if (resolved is null)
            return localBytes.Length > 0 ? localBytes : importedBytes;
        return Encoding.UTF8.GetBytes(resolved);
    }

    private static DateTimeOffset TryReadTimestamp(JsonNode? node)
    {
        if (node is null) return DateTimeOffset.MinValue;
        try
        {
            if (DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                return dto;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException) { }
        return DateTimeOffset.MinValue;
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
