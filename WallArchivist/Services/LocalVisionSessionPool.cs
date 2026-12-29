using System.IO;
using System.Runtime;
using Microsoft.ML.OnnxRuntime;

namespace WallArchivist.Services;

/// <summary>
/// Thread-safe lazy-loading ONNX Runtime session holder with automatic idle disposal.
/// Keeps resting RAM at 0 MB before first use and releases native model weights after idle timeout.
/// </summary>
internal sealed class LazyOnnxSession : IDisposable
{
    private readonly string _modelPath;
    private readonly TimeSpan _idleTimeout;
    private readonly int _intraOpThreads;
    private readonly object _gate = new();
    private readonly Timer _idleTimer;
    private InferenceSession? _session;
    private int _inFlight;
    private bool _disposed;
    private bool _loadFailed;
    private bool _unloadRequested;
    private int _loadCount;
    private int _unloadCount;

    internal LazyOnnxSession(
        string modelPath,
        TimeSpan? idleTimeout = null,
        int? intraOpThreads = null)
    {
        _modelPath = modelPath;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(18);
        _intraOpThreads = intraOpThreads is > 0
            ? intraOpThreads.Value
            : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        _idleTimer = new Timer(_ => OnIdleTimeout(), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal string ModelPath => _modelPath;
    internal bool ModelExists => File.Exists(_modelPath);

    internal bool IsLoaded
    {
        get { lock (_gate) return _session is not null; }
    }

    internal bool LoadFailed
    {
        get { lock (_gate) return _loadFailed; }
    }

    internal static bool IsNativeLoadException(Exception ex) =>
        ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException;

    internal static bool IsRecoverableSessionException(Exception ex) =>
        ex is OnnxRuntimeException or IOException or UnauthorizedAccessException or InvalidDataException
        || IsNativeLoadException(ex);

    internal int LoadCount
    {
        get { lock (_gate) return _loadCount; }
    }

    internal int UnloadCount
    {
        get { lock (_gate) return _unloadCount; }
    }

    /// <summary>
    /// Runs <paramref name="work"/> against the lazily loaded <see cref="InferenceSession"/>.
    /// Returns <see langword="false"/> cleanly when the model file is missing or session initialization fails.
    /// </summary>
    internal bool TryExecute<T>(Func<InferenceSession, T> work, out T result)
    {
        result = default!;
        InferenceSession? session = AcquireSession();
        if (session is null) return false;

        try
        {
            result = work(session);
            return true;
        }
        finally
        {
            ReleaseSession();
        }
    }

    internal void UnloadNow()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            if (_disposed) return;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_session is null) return;
            if (_inFlight > 0)
            {
                _unloadRequested = true;
                return;
            }
            toDispose = _session;
            _session = null;
            _unloadRequested = false;
            _unloadCount++;
        }
        toDispose?.Dispose();
    }

    public void Dispose()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_inFlight == 0 && _session is not null)
            {
                toDispose = _session;
                _session = null;
                _unloadCount++;
            }
            else if (_session is not null)
            {
                _unloadRequested = true;
            }
        }
        toDispose?.Dispose();
        _idleTimer.Dispose();
    }

    private InferenceSession? AcquireSession()
    {
        lock (_gate)
        {
            if (_disposed || _loadFailed) return null;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _unloadRequested = false;

            if (_session is null)
            {
                if (!File.Exists(_modelPath)) return null;
                try
                {
                    using var options = CreateSessionOptions(_intraOpThreads);
                    _session = new InferenceSession(_modelPath, options);
                    _loadCount++;
                }
                catch (Exception ex) when (IsRecoverableSessionException(ex))
                {
                    if (IsNativeLoadException(ex))
                        _loadFailed = true;
                    System.Diagnostics.Debug.WriteLine($"ONNX session load failed ({_modelPath}): {ex.Message}");
                    return null;
                }
            }

            _inFlight++;
            return _session;
        }
    }

    private void ReleaseSession()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            _inFlight = Math.Max(0, _inFlight - 1);
            if (_inFlight == 0)
            {
                if (_disposed || _unloadRequested)
                {
                    toDispose = _session;
                    _session = null;
                    _unloadRequested = false;
                    if (toDispose is not null) _unloadCount++;
                }
                else if (_session is not null && _idleTimeout > TimeSpan.Zero)
                {
                    _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                }
            }
        }
        toDispose?.Dispose();
    }

    private void OnIdleTimeout()
    {
        bool hadSession = IsLoaded;
        UnloadNow();
        if (hadSession && !IsLoaded)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }
    }

    internal static SessionOptions CreateSessionOptions(int intraOpThreads) => new()
    {
        IntraOpNumThreads = Math.Clamp(intraOpThreads, 1, 4),
        InterOpNumThreads = 1,
        // Disable ORT's persistent CPU memory arena so unloading the session immediately returns
        // native weight/activation buffers instead of hoarding arena pages at rest.
        EnableCpuMemArena = false,
        EnableMemoryPattern = false,
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
    };
}

/// <summary>
/// Resolves bundled ONNX model asset paths and coordinates process-wide session unloading.
/// </summary>
internal static class LocalVisionModels
{
    internal const string AnimeFaceModelFile = "anime_face_v1.4_n.onnx";
    internal const string HumanFaceModelFile = "yunet_2023mar.onnx";
    internal const string VisualEncoderModelFile = "tinyclip_vit8m_uint8.onnx";
    internal const string SceneryBankFile = "visual-scenery-bank.json";
    internal const string ObjectBankFile = "visual-object-bank.json";
    internal const string VibeBankFile = "visual-vibe-bank.json";

    internal static string DefaultModelsDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "Models");

    internal static string ResolvePath(string fileName, string? modelsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(modelsDirectory))
            return Path.Combine(modelsDirectory, fileName);

        string primary = Path.Combine(DefaultModelsDirectory, fileName);
        if (File.Exists(primary)) return primary;

        // Fallback for unit-test runners launched from tests/*/bin/*
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "WallArchivist", "Assets", "Models", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return primary;
    }

    internal static void UnloadAllSharedSessions()
    {
        LocalFaceDetector.Shared.UnloadSessions();
        LocalVisualClassifier.Shared.UnloadSession();
    }
}
