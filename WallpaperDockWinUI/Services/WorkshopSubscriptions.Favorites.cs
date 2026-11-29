using System.Runtime.InteropServices;

namespace WallpaperDockWinUI.Services;

internal sealed record WorkshopFavoriteEditResult(IReadOnlySet<ulong> Succeeded, int Unconfirmed, int NotAttempted);

internal static partial class WorkshopSubscriptions
{
    public static Task<HashSet<ulong>> ReadFavoritesAsync(string? executable, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.ReadFavorites(cancellation);
            }
        }, cancellation);

    public static Task<WorkshopFavoriteEditResult> SetFavoritesAsync(string? executable, IReadOnlyList<ulong> ids,
        bool favorite, IProgress<int>? progress, CancellationToken cancellation) => Task.Run(() =>
        {
            var requested = ids.Where(id => id != 0).Distinct().ToArray();
            if (requested.Length == 0) return new WorkshopFavoriteEditResult(new HashSet<ulong>(), 0, 0);
            lock (Gate)
            {
                if (cancellation.IsCancellationRequested)
                    return new WorkshopFavoriteEditResult(new HashSet<ulong>(), 0, requested.Length);
                using var steam = new SteamWorkshopClient(executable);
                return steam.SetFavorites(requested, favorite, progress, cancellation);
            }
        });

    private sealed partial class SteamWorkshopClient
    {
        private const int FavoritedList = 5;
        private const int CreationDateDescending = 0;
        private const int FavoriteChangedCallbackId = 3407;

        // Steamworks UserFavoriteItemsListChanged_t on Windows.
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct FavoriteChangedCallback
        {
            public ulong PublishedFileId;
            public int Result;
            public byte WasAddRequest;
        }

        public HashSet<ulong> ReadFavorites(CancellationToken cancellation)
        {
            var favorites = new HashSet<ulong>();
            ReadUserItems(FavoritedList, CreationDateDescending, "收藏", item => favorites.Add(item.Id), cancellation);
            return favorites;
        }

        public WorkshopFavoriteEditResult SetFavorites(ulong[] ids, bool favorite, IProgress<int>? progress,
            CancellationToken cancellation)
        {
            var send = Export<ApiEditFavorite>(favorite ? "SteamAPI_ISteamUGC_AddItemToFavorites" : "SteamAPI_ISteamUGC_RemoveItemFromFavorites");
            var getResult = Export<ApiFavoriteResult>("SteamAPI_ISteamUtils_GetAPICallResult");
            int callbackSize = Marshal.SizeOf<FavoriteChangedCallback>();
            var succeeded = new HashSet<ulong>();
            var unconfirmed = new HashSet<ulong>();
            int attempted = 0;
            foreach (var batch in ids.Chunk(8))
            {
                if (cancellation.IsCancellationRequested) break;
                RunItemCalls(batch, id => send(_ugc, AppId, id), ConfirmFavorite, succeeded, unconfirmed);
                attempted += batch.Length;
                progress?.Report(attempted);
                if (batch.All(unconfirmed.Contains)) break;
            }
            return new(succeeded, unconfirmed.Count, ids.Length - attempted);

            bool ConfirmFavorite(ulong id, ulong call) =>
                getResult(_utils, call, out var result, callbackSize, FavoriteChangedCallbackId, out bool failed)
                && !failed && result.PublishedFileId == id && result.Result == ResultOk && (result.WasAddRequest != 0) == favorite;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiEditFavorite(nint self, uint appId, ulong id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiFavoriteResult(nint self, ulong call, out FavoriteChangedCallback result, int size,
            int expected, [MarshalAs(UnmanagedType.I1)] out bool failed);
    }
}
