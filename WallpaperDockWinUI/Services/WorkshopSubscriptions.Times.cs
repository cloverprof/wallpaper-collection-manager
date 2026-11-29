using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WallpaperDockWinUI.Services;

internal static partial class WorkshopSubscriptions
{
    public static Task<IReadOnlyDictionary<ulong, uint>> ReadSubscriptionTimesAsync(string? executable) =>
        Task.Run<IReadOnlyDictionary<ulong, uint>>(() =>
        {
            lock (Gate)
            {
                using var steam = new SteamWorkshopClient(executable);
                return steam.ReadSubscriptionTimes();
            }
        });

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

        // SteamUGCDetails_t on Windows stores the date added to the user list after the title,
        // description, owner, and publication times. Reserve space for the rest of the native structure.
        [StructLayout(LayoutKind.Explicit, Size = 16_384)]
        private struct SubscriptionDetails
        {
            [FieldOffset(0)] public ulong Id;
            [FieldOffset(8)] public int Result;
            [FieldOffset(20)] public uint ConsumerAppId;
            [FieldOffset(8176)] public uint AddedToUserList;
        }

        public Dictionary<ulong, uint> ReadSubscriptionTimes()
        {
            var times = new Dictionary<ulong, uint>();
            ReadUserItems(SubscribedList, SubscriptionDateDescending, "订阅时间", item =>
            {
                if (item.AddedToUserList != 0) times[item.Id] = item.AddedToUserList;
            }, CancellationToken.None);
            return times;
        }

        private void ReadUserItems(int list, int order, string description, Action<SubscriptionDetails> collect,
            CancellationToken cancellation)
        {
            var getUser = NativeLibrary.TryGetExport(_library, "SteamAPI_SteamUser_v023", out nint userExport)
                ? Marshal.GetDelegateForFunctionPointer<ApiInterface>(userExport)
                : Export<ApiInterface>("SteamAPI_SteamUser_v022");
            nint user = getUser();
            ulong steamId = user == 0 ? 0 : Export<ApiSteamId>("SteamAPI_ISteamUser_GetSteamID")(user);
            uint accountId = unchecked((uint)steamId);
            if (accountId == 0) throw new InvalidOperationException("请先登录 Steam。");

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
                            throw new InvalidOperationException($"Steam 无法创建{description}查询。");
                        ulong call = send(_ugc, query);
                        pending.Add(query, call);
                        if (call == 0) throw new InvalidOperationException($"Steam 无法提交{description}查询。");
                    }

                    var elapsed = Stopwatch.StartNew();
                    while (pending.Count > 0 && elapsed.Elapsed < TimeSpan.FromSeconds(10))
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
                                throw new InvalidOperationException($"Steam 未返回有效的{description}查询结果。");

                            matchingItems = completed.Total;
                            for (uint index = 0; index < completed.Count; index++)
                            {
                                if (getResult(_ugc, query, index, out var item) && item.Result == ResultOk
                                    && item.ConsumerAppId == AppId && item.Id != 0)
                                    collect(item);
                            }
                            pending.Remove(query);
                            release(_ugc, query);
                        }
                        if (pending.Count > 0) Thread.Sleep(40);
                    }
                    if (pending.Count > 0) throw new TimeoutException($"Steam 查询{description}超时。");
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
