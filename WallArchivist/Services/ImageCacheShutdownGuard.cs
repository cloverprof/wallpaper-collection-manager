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
