using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public sealed record WorkshopSubscribedStats(
    uint SubscribedUnix,
    uint CreatedUnix,
    uint UpdatedUnix,
    ulong Subscribers,
    ulong LifetimeSubscribers,
    ulong Favorites,
    uint VotesUp,
    uint VotesDown,
    float Score,
    bool AcceptedForUse)
{
    public int ApprovalPercent
    {
        get
        {
            ulong total = (ulong)VotesUp + VotesDown;
            if (total > 0) return (int)Math.Round(VotesUp * 100.0 / total);
            return Score > 0 ? Math.Clamp((int)Math.Round(Score * 100.0), 0, 100) : 0;
        }
    }

    public double EffectiveScore
    {
        get
        {
            if (Score > 0) return Score;
            ulong total = (ulong)VotesUp + VotesDown;
            return total > 0 ? (double)VotesUp / total : 0.0;
        }
    }
}

internal static partial class WorkshopSubscriptions
{
    private const int StatsCacheVersion = 1;
    internal sealed record StatsCachePayload(int Version, Dictionary<string, WorkshopSubscribedStats> Entries);

    public static uint ResolveSubscriptionTime(
        WallpaperInfo wallpaper,
        IReadOnlyDictionary<ulong, WorkshopSubscribedStats> workshopStats,
        IReadOnlyDictionary<ulong, uint>? subscriptionTimes = null)
    {
        ulong id = IdOf(wallpaper);
        if (id != 0 && workshopStats.TryGetValue(id, out var st) && st.SubscribedUnix != 0)
            return st.SubscribedUnix;
        if (id != 0 && subscriptionTimes is not null && subscriptionTimes.TryGetValue(id, out uint time) && time != 0)
            return time;
        return wallpaper.LocalCreatedUnix != 0 ? wallpaper.LocalCreatedUnix : wallpaper.LocalModifiedUnix;
    }

    public static uint ResolveCreationTime(
        WallpaperInfo wallpaper,
        IReadOnlyDictionary<ulong, WorkshopSubscribedStats> workshopStats)
    {
        ulong id = IdOf(wallpaper);
        if (id != 0 && workshopStats.TryGetValue(id, out var st) && st.CreatedUnix != 0)
            return st.CreatedUnix;
        return wallpaper.LocalCreatedUnix != 0 ? wallpaper.LocalCreatedUnix : wallpaper.LocalModifiedUnix;
    }

    public static uint ResolveUpdateTime(
        WallpaperInfo wallpaper,
        IReadOnlyDictionary<ulong, WorkshopSubscribedStats> workshopStats)
    {
        ulong id = IdOf(wallpaper);
        if (id != 0 && workshopStats.TryGetValue(id, out var st) && st.UpdatedUnix != 0)
            return st.UpdatedUnix;
        return wallpaper.LocalModifiedUnix != 0 ? wallpaper.LocalModifiedUnix : wallpaper.LocalCreatedUnix;
    }

    public static string? FormatShortDate(uint unixSeconds, bool includeDay)
    {
        if (unixSeconds == 0) return null;
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        return dt.ToString(includeDay ? "yyyy-MM-dd" : "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static int CompareUintMetric(uint left, uint right, bool descending)
    {
        if (left == right) return 0;
        if (left == 0) return 1;
        if (right == 0) return -1;
        return descending ? right.CompareTo(left) : left.CompareTo(right);
    }

    public static Task<IReadOnlyDictionary<ulong, uint>> ReadSubscriptionTimesAsync(
        string? executable,
        CancellationToken cancellation = default) =>
        Task.Run<IReadOnlyDictionary<ulong, uint>>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.ReadSubscriptionTimes(cancellation);
            }
        }, cancellation);

    public static Task<IReadOnlyDictionary<ulong, WorkshopSubscribedStats>> ReadSubscribedStatsAsync(
        string? executable,
        CancellationToken cancellation = default) =>
        Task.Run<IReadOnlyDictionary<ulong, WorkshopSubscribedStats>>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.ReadSubscribedStats(cancellation);
            }
        }, cancellation);

    public static Dictionary<ulong, WorkshopSubscribedStats> ReadStatsCache(string profileDirectory)
    {
        var result = new Dictionary<ulong, WorkshopSubscribedStats>();
        if (string.IsNullOrWhiteSpace(profileDirectory)) return result;
        string path = Path.Combine(profileDirectory, "workshop.stats-cache.json");
        try
        {
            if (!File.Exists(path)) return result;
            StatsCachePayload? payload;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                payload = JsonSerializer.Deserialize(fs, BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload);
            if (payload is not { Version: StatsCacheVersion, Entries: not null }) return result;
            foreach (var (key, value) in payload.Entries)
            {
                if (value is not null && ulong.TryParse(key, out ulong id) && id != 0)
                    result[id] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"Could not read workshop stats cache: {ex.Message}");
        }
        return result;
    }

    public static void SaveStatsCache(string profileDirectory, IReadOnlyDictionary<ulong, WorkshopSubscribedStats> stats)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) return;
        string path = Path.Combine(profileDirectory, "workshop.stats-cache.json");
        try
        {
            var dict = new Dictionary<string, WorkshopSubscribedStats>(stats.Count, StringComparer.Ordinal);
            foreach (var (id, value) in stats)
            {
                if (id != 0 && value is not null) dict[id.ToString()] = value;
            }
            var payload = new StatsCachePayload(StatsCacheVersion, dict);
            ClassificationStore.WriteAtomic(path, JsonSerializer.Serialize(payload, BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"Could not write workshop stats cache: {ex.Message}");
        }
    }

    private sealed partial class SteamWorkshopClient
    {
        private const int SubscribedList = 6;
        private const int AllWorkshopTypes = -1;
        private const int SubscriptionDateDescending = 4;
        private const int QueryCompletedCallbackId = 3401;
        private const uint ResultsPerPage = 50;
        private const uint PagesPerBatch = 6;

        // SteamUGCQueryCompleted_t on Windows. The tail contains the cache flag and cursor.
        [StructLayout(LayoutKind.Explicit, Size = 280)]
        private struct SubscriptionQueryCompleted
        {
            [FieldOffset(0)] public ulong Query;
            [FieldOffset(8)] public int Result;
            [FieldOffset(12)] public uint Count;
            [FieldOffset(16)] public uint Total;
        }

        // SteamUGCDetails_t on Windows x64 (Pack = 8). Verified empirically against Wallpaper Engine's steam_api64.dll.
        [StructLayout(LayoutKind.Explicit, Size = 16_384)]
        private struct SubscriptionDetails
        {
            [FieldOffset(0)] public ulong Id;
            [FieldOffset(8)] public int Result;
            [FieldOffset(20)] public uint ConsumerAppId;
            [FieldOffset(8168)] public uint CreatedUnix;
            [FieldOffset(8172)] public uint UpdatedUnix;
            [FieldOffset(8176)] public uint AddedToUserList;
            [FieldOffset(8185)] public byte AcceptedForUse;
            [FieldOffset(9756)] public uint VotesUp;
            [FieldOffset(9760)] public uint VotesDown;
            [FieldOffset(9764)] public float Score;
        }

        public Dictionary<ulong, uint> ReadSubscriptionTimes(CancellationToken cancellation = default)
        {
            var times = new Dictionary<ulong, uint>();
            ReadUserItems(SubscribedList, SubscriptionDateDescending, "订阅时间", item =>
            {
                if (item.AddedToUserList != 0) times[item.Id] = item.AddedToUserList;
            }, cancellation);
            return times;
        }

        public Dictionary<ulong, WorkshopSubscribedStats> ReadSubscribedStats(CancellationToken cancellation = default)
        {
            var stats = new Dictionary<ulong, WorkshopSubscribedStats>();
            var getStat = NativeLibrary.TryGetExport(_library, "SteamAPI_ISteamUGC_GetQueryUGCStatistic", out nint statExport)
                ? Marshal.GetDelegateForFunctionPointer<ApiGetStatistic>(statExport)
                : null;
            ReadUserItemsWithHandle(SubscribedList, SubscriptionDateDescending, "工坊统计", (query, index, item) =>
            {
                ulong subs = 0, favs = 0, uniqueSubs = 0;
                if (getStat is not null)
                {
                    getStat(_ugc, query, index, 0, out subs);
                    getStat(_ugc, query, index, 1, out favs);
                    getStat(_ugc, query, index, 3, out uniqueSubs);
                }
                stats[item.Id] = new WorkshopSubscribedStats(
                    item.AddedToUserList,
                    item.CreatedUnix,
                    item.UpdatedUnix,
                    subs,
                    uniqueSubs,
                    favs,
                    item.VotesUp,
                    item.VotesDown,
                    item.Score,
                    item.AcceptedForUse != 0);
            }, cancellation);
            return stats;
        }

        private void ReadUserItems(int list, int order, string description, Action<SubscriptionDetails> collect,
            CancellationToken cancellation) =>
            ReadUserItemsWithHandle(list, order, description, (_, _, item) => collect(item), cancellation);

        private void ReadUserItemsWithHandle(int list, int order, string description,
            Action<ulong, uint, SubscriptionDetails> collect, CancellationToken cancellation)
        {
            var getUser = NativeLibrary.TryGetExport(_library, "SteamAPI_SteamUser_v023", out nint userExport)
                ? Marshal.GetDelegateForFunctionPointer<ApiInterface>(userExport)
                : Export<ApiInterface>("SteamAPI_SteamUser_v022");
            nint user = getUser();
            ulong steamId = user == 0 ? 0 : Export<ApiSteamId>("SteamAPI_ISteamUser_GetSteamID")(user);
            uint accountId = unchecked((uint)steamId);
            if (accountId == 0) throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamNotLoggedIn());

            var create = Export<ApiCreateSubscriptionQuery>("SteamAPI_ISteamUGC_CreateQueryUserUGCRequest");
            var send = Export<ApiSendSubscriptionQuery>("SteamAPI_ISteamUGC_SendQueryUGCRequest");
            var getResult = Export<ApiSubscriptionDetails>("SteamAPI_ISteamUGC_GetQueryUGCResult");
            var release = Export<ApiReleaseSubscriptionQuery>("SteamAPI_ISteamUGC_ReleaseQueryUGCRequest");
            var getCompletion = Export<ApiSubscriptionQueryCompletion>("SteamAPI_ISteamUtils_GetAPICallResult");

            uint total = ReadPages(1, 1);
            uint pages = total == 0 ? 0 : 1 + (total - 1) / ResultsPerPage;
            for (uint page = 2; page <= pages; page += PagesPerBatch)
                ReadPages(page, Math.Min(PagesPerBatch, pages - page + 1));

            uint ReadPages(uint firstPage, uint count)
            {
                var pending = new Dictionary<ulong, ulong>();
                uint matchingItems = 0;
                try
                {
                    for (uint page = firstPage; page < firstPage + count; page++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        ulong query = create(_ugc, accountId, list, AllWorkshopTypes, order, AppId, AppId, page);
                        if (query is 0 or ulong.MaxValue)
                            throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed($"CreateQueryUserUGCRequest:{description}"));
                        ulong call = send(_ugc, query);
                        pending.Add(query, call);
                        if (call == 0) throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed($"SendQueryUserUGCRequest:{description}"));
                    }

                    var elapsed = Stopwatch.StartNew();
                    while (pending.Count > 0 && elapsed.Elapsed < TimeSpan.FromSeconds(15))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        _pump();
                        foreach (var (query, call) in pending.ToArray())
                        {
                            if (!_callComplete(_utils, call, out bool failed)) continue;
                            if (failed || !getCompletion(_utils, call, out var completed,
                                    Marshal.SizeOf<SubscriptionQueryCompleted>(), QueryCompletedCallbackId, out failed)
                                || failed || completed.Query != query || completed.Result != ResultOk
                                || completed.Count > ResultsPerPage)
                                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed(failed ? $"QueryUserUGCResult:{description}:APICallFailed" : $"QueryUserUGCResult:{description}"));

                            matchingItems = completed.Total;
                            for (uint index = 0; index < completed.Count; index++)
                            {
                                if (getResult(_ugc, query, index, out var item) && item.Result == ResultOk
                                    && item.ConsumerAppId == AppId && item.Id != 0)
                                    collect(query, index, item);
                            }
                            pending.Remove(query);
                            release(_ugc, query);
                        }
                        if (pending.Count > 0) Thread.Sleep(40);
                    }
                    if (pending.Count > 0) throw new TimeoutException(UiText.Format($"Steam 查询{description}超时。"));
                    return matchingItems;
                }
                finally
                {
                    foreach (ulong query in pending.Keys) release(_ugc, query);
                }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiSteamId(nint self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiCreateSubscriptionQuery(nint self, uint account, int list, int type, int order,
            uint creatorApp, uint consumerApp, uint page);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiSendSubscriptionQuery(nint self, ulong query);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiReleaseSubscriptionQuery(nint self, ulong query);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSubscriptionDetails(nint self, ulong query, uint index, out SubscriptionDetails details);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSubscriptionQueryCompletion(nint self, ulong call, out SubscriptionQueryCompleted result,
            int size, int expected, [MarshalAs(UnmanagedType.I1)] out bool failed);
    }
}
