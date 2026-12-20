using WallArchivist.Classification;

namespace WallArchivist.Services;

// Window dispatcher owns the requests. The catalog owns HTTP, the two-request
// concurrency limit, positive session cache and shared 429 backoff.
internal sealed class WorkshopAuthorResolver(IWorkshopSearchGateway gateway, CancellationToken lifetime)
{
    private sealed class Request(CancellationTokenSource source, Task<string?> task)
    {
        public CancellationTokenSource Source { get; } = source;
        public Task<string?> Task { get; } = task;
        public int Readers;
    }

    private readonly Dictionary<ulong, Request> _pending = [];
    private readonly SemaphoreSlim _pace = new(1, 1);
    private long _nextStart;

    public async Task<string?> ResolveAsync(WorkshopRemoteItem item, CancellationToken ct)
    {
        if (lifetime.IsCancellationRequested || ct.IsCancellationRequested) return null;
        ulong owner = item.OwnerSteamId;
        if (owner == 0) return null;
        string? cached = gateway.GetCachedAuthorName(owner);
        if (!string.IsNullOrWhiteSpace(cached)) return cached;
        if (SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out cached)) return cached;

        if (!_pending.TryGetValue(owner, out var request))
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            request = new(source, FetchAsync(owner, source.Token));
            _pending.Add(owner, request);
        }
        request.Readers++;
        try { return await request.Task.WaitAsync(ct); }
        finally
        {
            if (--request.Readers == 0)
            {
                _pending.Remove(owner);
                try { request.Source.Cancel(); } catch (ObjectDisposedException) { }
                request.Source.Dispose();
            }
        }
    }

    private async Task<string?> FetchAsync(ulong owner, CancellationToken ct)
    {
        try
        {
            await Task.Delay(150, ct); // Skip rows passing through on a fast scroll.
            await _pace.WaitAsync(ct);
            try
            {
                long wait = _nextStart - Environment.TickCount64;
                if (wait > 0) await Task.Delay((int)wait, ct);
                _nextStart = Environment.TickCount64 + 300;
            }
            finally { _pace.Release(); }
            return await SteamWorkshopCatalog.LookupAuthorNameAsync(owner, ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopAuthorResolver skipped {owner}: {ex.GetType().Name}");
            return null;
        }
    }
}
