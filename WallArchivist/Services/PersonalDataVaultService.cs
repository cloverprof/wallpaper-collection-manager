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
public sealed partial class PersonalDataVaultService : IDisposable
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
        VisualObjectIndex.FileName,              // visual-object-index.json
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
}
