using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace WallArchivist.Services;

internal sealed record WorkshopUnsubscribeResult(IReadOnlySet<ulong> Succeeded, IReadOnlySet<ulong> AlreadyAbsent,
    IReadOnlySet<ulong> Unconfirmed, IReadOnlySet<ulong> NotAttempted);

internal static partial class WorkshopSubscriptions
{
    private const uint AppId = 431960;
    private const long PersistentClientIdleMs = 90_000;
    private static readonly object Gate = new();
    private static SteamWorkshopClient? _sharedClient;
    private static string? _sharedClientExecutable;
    private static long _sharedClientLastUsedTickMs;
    private static Timer? _sharedClientIdleTimer;
    private static int _nativeInitCount;

    static WorkshopSubscriptions()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownPersistentClient();
    }

    internal static int NativeInitCount => Volatile.Read(ref _nativeInitCount);

    internal static void ResetNativeInitCountForTesting() =>
        Interlocked.Exchange(ref _nativeInitCount, 0);

    /// <summary>
    /// Reuses a single persistent SteamWorkshopClient per executable path (disposed after 90s idle or app exit),
    /// eliminating the +11.8 MB / +4 OS handle leak per SteamAPI_InitFlat/Shutdown cycle.
    /// MUST be called while holding <see cref="Gate"/>.
    /// </summary>
    private static SteamWorkshopClient AcquireClientLocked(string? executable)
    {
        string normalized = (executable ?? "").Trim();
        if (_sharedClient is not null
            && string.Equals(_sharedClientExecutable, normalized, StringComparison.OrdinalIgnoreCase))
        {
            _sharedClientLastUsedTickMs = Environment.TickCount64;
            ScheduleIdleShutdownLocked();
            return _sharedClient;
        }

        DisposeSharedClientLocked();
        var client = new SteamWorkshopClient(executable);
        Interlocked.Increment(ref _nativeInitCount);
        _sharedClient = client;
        _sharedClientExecutable = normalized;
        _sharedClientLastUsedTickMs = Environment.TickCount64;
        ScheduleIdleShutdownLocked();
        return client;
    }

    internal static void ShutdownPersistentClient()
    {
        lock (Gate)
        {
            DisposeSharedClientLocked();
        }
    }

    private static void ScheduleIdleShutdownLocked()
    {
        _sharedClientIdleTimer ??= new Timer(_ => TryDisposeIdleClient(), null, Timeout.Infinite, Timeout.Infinite);
        try { _sharedClientIdleTimer.Change(PersistentClientIdleMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private static void TryDisposeIdleClient()
    {
        if (!Monitor.TryEnter(Gate))
        {
            // A native operation is currently holding Gate; re-arm so the persistent client
            // still idles out once the active call finishes instead of staying alive forever.
            if (Volatile.Read(ref _sharedClientIdleTimer) is { } busyTimer)
            {
                try { busyTimer.Change(PersistentClientIdleMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
            }
            return;
        }
        try
        {
            if (_sharedClient is null)
                return;

            long remaining = PersistentClientIdleMs - (Environment.TickCount64 - _sharedClientLastUsedTickMs);
            if (remaining <= 1000)
            {
                DisposeSharedClientLocked();
            }
            else if (_sharedClientIdleTimer is { } timer)
            {
                try { timer.Change(remaining, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
            }
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    private static void DisposeSharedClientLocked()
    {
        if (_sharedClientIdleTimer is { } timer)
        {
            try { timer.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
        if (_sharedClient is { } client)
        {
            _sharedClient = null;
            _sharedClientExecutable = null;
            try { client.Dispose(); }
            catch (Exception ex) { Debug.WriteLine($"SteamWorkshopClient dispose skipped: {ex.GetType().Name}"); }
        }
    }

    public static ulong IdOf(WallpaperInfo wallpaper) =>
        ulong.TryParse(wallpaper.WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;

    internal static bool IsSafeOrphanWorkshopFolder(string? folderPath, ulong expectedWorkshopId = 0)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Path.IsPathFullyQualified(folderPath))
            return false;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(folderPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string leaf = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(leaf) || !leaf.All(char.IsAsciiDigit))
            return false;
        if (!ulong.TryParse(leaf, NumberStyles.None, CultureInfo.InvariantCulture, out ulong folderId) || folderId == 0)
            return false;
        if (expectedWorkshopId != 0 && folderId != expectedWorkshopId)
            return false;

        string? appIdDir = Path.GetDirectoryName(normalized);
        string? contentDir = appIdDir is null ? null : Path.GetDirectoryName(appIdDir);
        string? workshopDir = contentDir is null ? null : Path.GetDirectoryName(contentDir);
        string? steamAppsDir = workshopDir is null ? null : Path.GetDirectoryName(workshopDir);

        return string.Equals(Path.GetFileName(appIdDir), "431960", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(contentDir), "content", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(workshopDir), "workshop", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(steamAppsDir), "steamapps", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? TryResolveSafeOrphanWorkshopFolder(WallpaperInfo wallpaper)
    {
        string? projectPath = wallpaper.ProjectJsonPath;
        if (string.IsNullOrWhiteSpace(projectPath)) return null;
        string? folder = Path.GetDirectoryName(projectPath);
        if (string.IsNullOrWhiteSpace(folder)) return null;
        ulong id = IdOf(wallpaper);
        if (!IsSafeOrphanWorkshopFolder(folder, id)) return null;
        if (!Directory.Exists(folder) || !File.Exists(projectPath)) return null;
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return null;
            if ((File.GetAttributes(projectPath) & FileAttributes.ReparsePoint) != 0) return null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        return Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static bool TryMoveOrphanFolderToRecycleBin(string folderPath, ulong expectedWorkshopId, out string? error)
    {
        error = null;
        if (!IsSafeOrphanWorkshopFolder(folderPath, expectedWorkshopId))
        {
            error = "Refused to delete path outside steamapps\\workshop\\content\\431960\\<id>.";
            return false;
        }

        string normalized = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(normalized))
            return true;

        try
        {
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
            {
                error = "Refused to delete symlink or junction directory.";
                return false;
            }
            string projectJson = Path.Combine(normalized, "project.json");
            if (!File.Exists(projectJson))
            {
                error = "Missing project.json inside target folder.";
                return false;
            }

            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                normalized,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static Task<WorkshopUnsubscribeResult> UnsubscribeAsync(string? executable,
        IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate) return Unsubscribe(executable, ids, progress, cancellation);
        });

    private static WorkshopUnsubscribeResult Unsubscribe(string? executable, IReadOnlyList<ulong> ids,
        IProgress<int>? progress, CancellationToken cancellation)
    {
        var requested = ids.Where(id => id != 0).Distinct().ToArray();
        var succeeded = new HashSet<ulong>();
        var unconfirmed = new HashSet<ulong>();
        var notAttempted = requested.ToHashSet();
        if (notAttempted.Count == 0 || cancellation.IsCancellationRequested)
            return new(succeeded, new HashSet<ulong>(), unconfirmed, notAttempted);

        var steam = AcquireClientLocked(executable);
        var subscribed = steam.Subscribed();
        var absent = requested.Where(id => !subscribed.Contains(id)).ToHashSet();
        notAttempted.ExceptWith(absent);
        progress?.Report(absent.Count);
        foreach (var chunk in requested.Where(subscribed.Contains).Chunk(8))
        {
            if (cancellation.IsCancellationRequested) break;
            steam.Unsubscribe(chunk, succeeded, unconfirmed, cancellation);
            notAttempted.ExceptWith(chunk);
            progress?.Report(requested.Length - notAttempted.Count);
            // Stop sending new requests if a whole batch received no successful Steam acknowledgement.
            if (chunk.All(unconfirmed.Contains)) break;
        }
        return new(succeeded, absent, unconfirmed, notAttempted);
    }

    private sealed partial class SteamWorkshopClient : IDisposable
    {
        // Steamworks SDK RemoteStorageUnsubscribePublishedFileResult_t (Windows callback packing).
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct UnsubscribeCallback
        {
            public int Result;
            public ulong PublishedFileId;
        }

        private const int UnsubscribeCallbackId = 1315;
        private const int ResultOk = 1;
        private readonly nint _library;
        private readonly nint _utils;
        private readonly nint _ugc;
        private readonly ApiVoid _shutdown;
        private readonly ApiVoid _pump;
        private readonly ApiCount _subscribedCount;
        private readonly ApiSubscribed _subscribedItems;
        private readonly ApiUnsubscribe _unsubscribe;
        private readonly ApiCallComplete _callComplete;
        private readonly ApiCallResult _callResult;

        public SteamWorkshopClient(string? executable)
        {
            if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeNotInstalled());
            string libraryName = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "steam_api64.dll",
                Architecture.X86 => "steam_api.dll",
                _ => throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed("UnsupportedArchitecture"))
            };
            string libraryPath = Path.Combine(Path.GetDirectoryName(executable)!, "bin", libraryName);
            try
            {
                _library = NativeLibrary.Load(libraryPath, typeof(WorkshopSubscriptions).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed(ex.GetType().Name), ex);
            }
            bool initialized = false;
            try
            {
                _shutdown = Export<ApiVoid>("SteamAPI_Shutdown");
                _pump = Export<ApiVoid>("SteamAPI_RunCallbacks");
                var getAppId = Export<ApiAppId>("SteamAPI_ISteamUtils_GetAppID");
                _subscribedCount = Export<ApiCount>("SteamAPI_ISteamUGC_GetNumSubscribedItems");
                _subscribedItems = Export<ApiSubscribed>("SteamAPI_ISteamUGC_GetSubscribedItems");
                _unsubscribe = Export<ApiUnsubscribe>("SteamAPI_ISteamUGC_UnsubscribeItem");
                _callComplete = Export<ApiCallComplete>("SteamAPI_ISteamUtils_IsAPICallCompleted");
                _callResult = Export<ApiCallResult>("SteamAPI_ISteamUtils_GetAPICallResult");
                Initialize();
                initialized = true;
                _utils = Export<ApiInterface>("SteamAPI_SteamUtils_v010")();
                _ugc = NativeLibrary.TryGetExport(_library, "SteamAPI_SteamUGC_v020", out nint ugcExport)
                    ? Marshal.GetDelegateForFunctionPointer<ApiInterface>(ugcExport)()
                    : Export<ApiInterface>("SteamAPI_SteamUGC_v021")();
                if (_utils == 0 || _ugc == 0 || getAppId(_utils) != AppId)
                    throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed("WrongAppIdOrNullInterface"));
            }
            catch (WorkshopDiagnosticException)
            {
                if (initialized) _shutdown!();
                NativeLibrary.Free(_library);
                throw;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
            {
                if (initialized) _shutdown!();
                NativeLibrary.Free(_library);
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed(ex.GetType().Name), ex);
            }
            catch
            {
                if (initialized) _shutdown!();
                NativeLibrary.Free(_library);
                throw;
            }
        }

        private void Initialize()
        {
            const string appIdVariable = "SteamAppId";
            const string gameIdVariable = "SteamGameId";
            string? previousAppId = Environment.GetEnvironmentVariable(appIdVariable);
            string? previousGameId = Environment.GetEnvironmentVariable(gameIdVariable);
            string id = AppId.ToString(CultureInfo.InvariantCulture);
            nint error = Marshal.AllocHGlobal(1024);
            try
            {
                Marshal.WriteByte(error, 0, 0);
                Environment.SetEnvironmentVariable(appIdVariable, id);
                Environment.SetEnvironmentVariable(gameIdVariable, id);
                int status = Export<ApiInit>("SteamAPI_InitFlat")(error);
                if (status != 0)
                {
                    string nativeError = ReadUtf8Z(error, 1024);
                    var diag = WorkshopDiagnostics.TryClassifySteamInitError(IsSteamClientRunning(), nativeError);
                    throw new WorkshopDiagnosticException(diag);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(appIdVariable, previousAppId);
                Environment.SetEnvironmentVariable(gameIdVariable, previousGameId);
                Marshal.FreeHGlobal(error);
            }
        }

        public HashSet<ulong> Subscribed()
        {
            _pump();
            var items = new ulong[_subscribedCount(_ugc, true)];
            if (items.Length == 0) return [];
            var count = _subscribedItems(_ugc, items, (uint)items.Length, true);
            return items.Take((int)Math.Min(count, (uint)items.Length)).Where(id => id != 0).ToHashSet();
        }

        public void Unsubscribe(ulong[] ids, HashSet<ulong> succeeded, HashSet<ulong> unconfirmed, CancellationToken cancellation = default)
        {
            RunItemCalls(ids, id => _unsubscribe(_ugc, id), ConfirmUnsubscribe, succeeded, unconfirmed, cancellation);
        }

        private bool ConfirmUnsubscribe(ulong id, ulong call) =>
            _callResult(_utils, call, out var result, Marshal.SizeOf<UnsubscribeCallback>(),
                UnsubscribeCallbackId, out bool failed) && !failed && result.PublishedFileId == id && result.Result == ResultOk;

        private void RunItemCalls(ulong[] ids, Func<ulong, ulong> send, Func<ulong, ulong, bool> confirm,
            HashSet<ulong> succeeded, HashSet<ulong> unconfirmed, CancellationToken cancellation = default)
        {
            var pending = ids.ToDictionary(id => id, send);
            foreach (ulong id in ids.Where(id => pending[id] == 0))
            {
                pending.Remove(id);
                unconfirmed.Add(id);
            }
            var deadline = Stopwatch.StartNew();
            while (pending.Count > 0 && deadline.Elapsed < TimeSpan.FromSeconds(10) && !cancellation.IsCancellationRequested)
            {
                _pump();
                foreach (var (id, call) in pending.ToArray())
                {
                    if (!_callComplete(_utils, call, out bool failed)) continue;
                    pending.Remove(id);
                    if (!failed && confirm(id, call))
                        succeeded.Add(id);
                    else unconfirmed.Add(id);
                }
                if (pending.Count > 0) Thread.Sleep(60);
            }
            unconfirmed.UnionWith(pending.Keys);
        }

        private T Export<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

        public void Dispose()
        {
            _shutdown();
            NativeLibrary.Free(_library);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ApiInit(nint errorBuffer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ApiVoid();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint ApiInterface();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiAppId(nint self);
        // The last argument is used by recent interfaces and is ignored by the older Windows C ABI.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiCount(nint self, [MarshalAs(UnmanagedType.I1)] bool includeDisabled);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiSubscribed(nint self, [Out] ulong[] items, uint count,
            [MarshalAs(UnmanagedType.I1)] bool includeDisabled);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiUnsubscribe(nint self, ulong id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiCallComplete(nint self, ulong call, [MarshalAs(UnmanagedType.I1)] out bool failed);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiCallResult(nint self, ulong call, out UnsubscribeCallback callback, int size,
            int expected, [MarshalAs(UnmanagedType.I1)] out bool failed);
    }
}
