namespace WallArchivist.Services;

/// <summary>
/// Thread-safe pause, generation, and permanent-shutdown gate for thumbnail decoding.
/// Keeps each generation's <see cref="CancellationTokenSource"/> alive via reference counting
/// until both the generation is retired and every active lease has exited, preventing
/// <see cref="ObjectDisposedException"/> races while guaranteeing immediate cancellation.
/// </summary>
public sealed class ImageCacheShutdownGuard
{
    public sealed class DecodeLease : IDisposable
    {
        private GenerationState? _state;

        internal DecodeLease(GenerationState state)
        {
            _state = state;
            Generation = state.Generation;
            Token = state.Token;
        }

        public int Generation { get; }
        public CancellationToken Token { get; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, null)?.Release();
        }
    }

    internal sealed class GenerationState
    {
        private readonly CancellationTokenSource _cts = new();
        private int _owners = 1;

        public GenerationState(int generation)
        {
            Generation = generation;
            Token = _cts.Token;
        }

        public int Generation { get; }
        public CancellationToken Token { get; }

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _owners);
                if (current <= 0) return false;
                if (Interlocked.CompareExchange(ref _owners, current + 1, current) == current)
                    return true;
            }
        }

        public void Cancel()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _owners) == 0)
                _cts.Dispose();
        }
    }

    private readonly object _gate = new();
    private GenerationState? _active = new(0);
    private int _generation;
    private bool _paused;
    private bool _shutdown;

    public bool IsPaused
    {
        get { lock (_gate) return _paused; }
    }

    public bool IsShutdown
    {
        get { lock (_gate) return _shutdown; }
    }

    public bool CanStartDecode
    {
        get { lock (_gate) return !_paused && !_shutdown; }
    }

    public int CurrentGeneration => Volatile.Read(ref _generation);

    public DecodeLease? TryEnterDecode()
    {
        lock (_gate)
        {
            if (_paused || _shutdown || _active is null) return null;
            return _active.TryAddRef() ? new DecodeLease(_active) : null;
        }
    }

    public bool IsCurrent(int generation)
    {
        lock (_gate)
            return !_paused && !_shutdown && _generation == generation;
    }

    public int ResetGeneration()
    {
        GenerationState? retired;
        int nextGen;
        lock (_gate)
        {
            if (_shutdown) return _generation;
            nextGen = ++_generation;
            retired = _active;
            _active = new GenerationState(nextGen);
        }
        retired?.Cancel();
        retired?.Release();
        return nextGen;
    }

    public bool SetPaused(bool paused)
    {
        GenerationState? retired = null;
        lock (_gate)
        {
            if (_shutdown)
            {
                if (_paused) return false;
                _paused = true;
                return true;
            }
            if (_paused == paused) return false;
            _paused = paused;
            if (paused)
            {
                int nextGen = ++_generation;
                retired = _active;
                _active = new GenerationState(nextGen);
            }
        }
        if (retired is not null)
        {
            retired.Cancel();
            retired.Release();
        }
        return true;
    }

    public bool Shutdown()
    {
        GenerationState? retired;
        lock (_gate)
        {
            if (_shutdown) return false;
            _shutdown = true;
            _paused = true;
            ++_generation;
            retired = _active;
            _active = null;
        }
        retired?.Cancel();
        retired?.Release();
        return true;
    }
}

/// <summary>
/// Zero-allocation fast-path helpers for image cache path normalization and GIF detection.
/// </summary>
internal static class ImageCachePathHelper
{
    internal static bool IsGifPath(string? path) =>
        path is { Length: >= 4 } && path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <paramref name="path"/> directly with zero allocations when it is already a
    /// canonical absolute Windows drive path (the 99.9% case from <c>ScanWallpapers</c>),
    /// falling back to <see cref="Path.GetFullPath(string)"/> for relative, forward-slash,
    /// UNC, or dot-segment paths.
    /// </summary>
    internal static string NormalizeFast(string path)
    {
        if (IsCanonicalWindowsDriveFilePath(path))
            return path;
        return Path.GetFullPath(path);
    }

    internal static bool IsCanonicalWindowsDriveFilePath(string path)
    {
        int len = path.Length;
        if (len < 4) return false;
        char drive = path[0];
        if (!((drive is >= 'A' and <= 'Z') || (drive is >= 'a' and <= 'z')))
            return false;
        if (path[1] != ':' || path[2] != '\\')
            return false;
        if (path[len - 1] is '\\' or ' ' or '.')
            return false;

        char prev = '\\';
        for (int i = 3; i < len; i++)
        {
            char c = path[i];
            if (c == '/') return false;
            if (c == '\\' && prev == '\\') return false;
            if (c == '.' && prev == '\\')
            {
                // Reject "\." and "\.." dot segments (allow dotfiles like "\.hidden").
                if (i + 1 == len || path[i + 1] == '\\') return false;
                if (path[i + 1] == '.' && (i + 2 == len || path[i + 2] == '\\')) return false;
            }
            prev = c;
        }
        return true;
    }
}
