using WallArchivist.Classification;

namespace WallArchivist.Services;

// Window dispatcher owns the requests. The catalog owns HTTP, the two-request
// concurrency limit, positive session cache and shared 429 backoff.
internal sealed class WorkshopAuthorResolver(IWorkshopSearchGateway gateway, CancellationToken lifetime) : IDisposable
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
    private bool _disposed;

    public async Task<string?> ResolveAsync(WorkshopRemoteItem item, CancellationToken ct)
    {
        if (_disposed || lifetime.IsCancellationRequested || ct.IsCancellationRequested) return null;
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
            bool acquired = false;
            try
            {
                await _pace.WaitAsync(ct);
                acquired = true;
                long wait = _nextStart - Environment.TickCount64;
                if (wait > 0) await Task.Delay((int)wait, ct);
                _nextStart = Environment.TickCount64 + 300;
            }
            finally
            {
                if (acquired)
                {
                    try { _pace.Release(); } catch (ObjectDisposedException) { }
                }
            }
            return await SteamWorkshopCatalog.LookupAuthorNameAsync(owner, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopAuthorResolver skipped {owner}: {ex.GetType().Name}");
            return null;
        }
    }

    public void CancelPending()
    {
        if (_disposed) return;
        foreach (var request in _pending.Values)
        {
            try { request.Source.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var request in _pending.Values)
        {
            try { request.Source.Cancel(); } catch (ObjectDisposedException) { }
            try { request.Source.Dispose(); } catch (ObjectDisposedException) { }
        }
        _pending.Clear();
        _pace.Dispose();
    }
}
