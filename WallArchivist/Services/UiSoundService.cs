using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WallArchivist.Services;

/// <summary>
/// Lightweight, shared-mode Win32 waveOut UI sound engine with:
/// - 0 MB RAM and 0 audio handles when disabled, in Low-Memory mode, or idle (>12 s).
/// - Zero steady-state heap allocations on the click hot path.
/// - Rapid overlapping playback (3-voice shared-mode pool via WAVE_MAPPER, never exclusive).
/// - Anti-spam throttle (40 ms) + micro-pitch jitter (±2%) + perceptual volume curve.
/// </summary>
internal sealed class UiSoundService : IDisposable
{
    internal const int IdleReleaseMs = 12_000;
    private const int MaxVoices = 3;
    private const int QueueCapacity = 4;
    private const int DefaultVoiceBufferSamples = 4096;
    private const uint WaveMapper = 0xFFFFFFFFu;
    private const uint CallbackNull = 0u;
    private const uint WhdrDone = 0x00000001u;
    private const uint WhdrPrepared = 0x00000002u;

    internal static UiSoundService Shared { get; } = new();

    private readonly object _queueGate = new();
    private readonly object _engineGate = new();
    private readonly UiSoundPlaybackThrottle _throttle = new();
    private readonly PlayRequest[] _queue = new PlayRequest[QueueCapacity];
    private readonly WorkerItem _worker;
    private readonly WaveOutVoice[] _voices = new WaveOutVoice[MaxVoices];

    private int _queueHead;
    private int _queueCount;
    private int _workerScheduled;
    private int _releaseRequested;
    private volatile bool _active;
    private volatile bool _disposed;
    private volatile SoundConfig _config = SoundConfig.Disabled;

    // Synthesized/loaded clips for the active pack only (3 slots: Tap, Confirm, SoftBack).
    // Cleared on pack change, disable, LowMemory, idle timeout, or Dispose.
    private short[]?[]? _cachedClips;
    private string? _cachedPackId;
    private string? _cachedCustomFolder;
    private Timer? _idleTimer;
    private Timer? _previewSecondTimer;
    private int _previewGeneration;
    private int _scheduledPreviewGeneration;
    private long _lastPlaybackTicks;
    private long _voiceUseSequence;

    private sealed record SoundConfig(bool Enabled, bool LowMemory, string PackId, double Volume, string CustomFolder)
    {
        internal static readonly SoundConfig Disabled = new(false, false, UiSoundPackIds.SoftGlass, 0.55, "");
        internal bool IsAudible => Enabled && !LowMemory && Volume > 0.001;
    }

    private struct PlayRequest
    {
        public UiSoundCue Cue;
        public double PitchRatio;
    }

    internal UiSoundService()
    {
        _worker = new WorkerItem(this);
        for (int i = 0; i < MaxVoices; i++)
            _voices[i] = new WaveOutVoice();
    }

    internal bool IsAudible => _active && !_disposed;

    internal int OpenVoiceCount
    {
        get
        {
            lock (_engineGate)
            {
                int count = 0;
                for (int i = 0; i < _voices.Length; i++)
                    if (_voices[i].IsOpen) count++;
                return count;
            }
        }
    }

    internal int CachedClipCount
    {
        get
        {
            lock (_engineGate)
            {
                if (_cachedClips is null) return 0;
                int count = 0;
                for (int i = 0; i < _cachedClips.Length; i++)
                    if (_cachedClips[i] is not null) count++;
                return count;
            }
        }
    }

    internal void Configure(AppearanceSettings settings)
    {
        var normalized = settings.Normalize();
        Configure(normalized.UiSoundsEnabled, normalized.LowMemory, normalized.UiSoundPack,
            normalized.UiSoundVolume, normalized.UiSoundCustomFolder);
    }

    internal void Configure(bool enabled, bool lowMemory, string? packId, double volume, string? customFolder)
    {
        if (_disposed) return;

        string normPack = UiSoundPackIds.Normalize(packId);
        double normVolume = double.IsFinite(volume) ? Math.Clamp(volume, 0.0, 1.0) : 0.55;
        string normFolder = customFolder?.Trim() ?? "";
        var next = new SoundConfig(enabled, lowMemory, normPack, normVolume, normFolder);
        _config = next;
        _active = next.IsAudible;

        // Pack/folder changes are reconciled lazily on the worker thread in GetOrLoadClipLocked
        // so Configure() never stalls the UI thread on _engineGate.
        if (!next.IsAudible)
        {
            ReleaseIdleResources();
        }
    }

    /// <summary>
    /// Hot-path UI click entry point. Returns immediately with zero allocations when disabled,
    /// in Low-Memory mode, or inside the 40 ms anti-spam throttle window.
    /// </summary>
    internal void Play(UiSoundCue cue) => EnqueuePlay(cue, bypassThrottle: false);

    /// <summary>
    /// Plays a single audition cue (e.g. pack switch or volume slider release), bypassing the 40 ms throttle.
    /// </summary>
    internal void PlayPreviewCue(UiSoundCue cue) => EnqueuePlay(cue, bypassThrottle: true);

    /// <summary>
    /// Plays the audition pair (Tap followed by Confirm 140 ms later) for the Settings Preview button.
    /// </summary>
    internal void PlayPreviewPair()
    {
        if (!_active || _disposed) return;
        int gen = Interlocked.Increment(ref _previewGeneration);
        EnqueuePlay(UiSoundCue.Tap, bypassThrottle: true);

        lock (_engineGate)
        {
            if (_disposed || !_active || Volatile.Read(ref _previewGeneration) != gen) return;
            _previewSecondTimer ??= new Timer(static state => ((UiSoundService)state!).OnPreviewSecondTick(),
                this, Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _scheduledPreviewGeneration, gen);
            _previewSecondTimer.Change(140, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Releases cached PCM clips and closes all open audio handles immediately (e.g. dock hide or toggle OFF).
    /// Non-blocking on the UI thread; teardown runs on the worker thread.
    /// </summary>
    internal void ReleaseIdleResources()
    {
        Interlocked.Increment(ref _previewGeneration);
        lock (_queueGate)
        {
            _queueHead = 0;
            _queueCount = 0;
            _throttle.Reset();
        }
        Interlocked.Exchange(ref _releaseRequested, 1);
        ScheduleWorker();
    }

    /// <summary>
    /// Synchronously releases all audio handles, pinned buffers, cached clips, and timers.
    /// Used during App.Cleanup() and deterministic tests.
    /// </summary>
    internal void ReleaseResourcesImmediate()
    {
        Interlocked.Increment(ref _previewGeneration);
        lock (_queueGate)
        {
            _queueHead = 0;
            _queueCount = 0;
            _throttle.Reset();
        }
        Interlocked.Exchange(ref _releaseRequested, 0);
        lock (_engineGate)
        {
            DisposeTimersLocked();
            CloseAllVoicesLocked();
            ClearClipCacheLocked();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
        ReleaseResourcesImmediate();
    }

    private void EnqueuePlay(UiSoundCue cue, bool bypassThrottle)
    {
        if (!_active || _disposed) return;

        long now = Stopwatch.GetTimestamp();
        double pitchRatio;
        lock (_queueGate)
        {
            if (!_active || _disposed) return;
            if (!_throttle.TryAcquire(now, Stopwatch.Frequency, bypassThrottle, out pitchRatio))
                return;

            int tail = (_queueHead + _queueCount) % QueueCapacity;
            if (_queueCount == QueueCapacity)
            {
                // Overwrite oldest queued cue so queue stays bounded without allocating.
                _queue[_queueHead] = new PlayRequest { Cue = cue, PitchRatio = pitchRatio };
                _queueHead = (_queueHead + 1) % QueueCapacity;
            }
            else
            {
                _queue[tail] = new PlayRequest { Cue = cue, PitchRatio = pitchRatio };
                _queueCount++;
            }
        }

        ScheduleWorker();
    }

    private void ScheduleWorker()
    {
        if (Interlocked.CompareExchange(ref _workerScheduled, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(_worker, preferLocal: false);
    }

    private void ProcessWork()
    {
        while (true)
        {
            bool releaseNow = Interlocked.Exchange(ref _releaseRequested, 0) != 0;
            if (releaseNow || _disposed || !_active)
            {
                lock (_engineGate)
                {
                    DisposeTimersLocked();
                    CloseAllVoicesLocked();
                    ClearClipCacheLocked();
                }
            }

            PlayRequest request = default;
            bool hasRequest = false;
            lock (_queueGate)
            {
                if (_queueCount > 0)
                {
                    request = _queue[_queueHead];
                    _queueHead = (_queueHead + 1) % QueueCapacity;
                    _queueCount--;
                    hasRequest = true;
                }
            }

            if (hasRequest && _active && !_disposed)
            {
                PlayOnEngine(request.Cue, request.PitchRatio);
                continue;
            }

            Interlocked.Exchange(ref _workerScheduled, 0);

            // Re-check after clearing scheduled flag to avoid lost wakeups.
            bool morePending;
            lock (_queueGate)
            {
                morePending = _queueCount > 0 || Volatile.Read(ref _releaseRequested) != 0;
            }
            if (!morePending) break;
            if (Interlocked.CompareExchange(ref _workerScheduled, 1, 0) != 0) break;
        }
    }

    private void PlayOnEngine(UiSoundCue cue, double pitchRatio)
    {
        var cfg = _config;
        if (!cfg.IsAudible || _disposed) return;

        lock (_engineGate)
        {
            if (_disposed || !_config.IsAudible) return;
            cfg = _config;

            short[] clip = GetOrLoadClipLocked(cfg, cue);
            if (clip.Length == 0) return;

            var voice = AcquireVoiceLocked();
            if (voice is null) return;

            if (voice.Play(clip, cfg.Volume, pitchRatio, ++_voiceUseSequence))
            {
                _lastPlaybackTicks = Stopwatch.GetTimestamp();
                ArmIdleTimerLocked();
            }
        }
    }

    private short[] GetOrLoadClipLocked(SoundConfig cfg, UiSoundCue cue)
    {
        if (_cachedClips is null
            || !string.Equals(_cachedPackId, cfg.PackId, StringComparison.Ordinal)
            || !string.Equals(_cachedCustomFolder, cfg.CustomFolder, StringComparison.OrdinalIgnoreCase))
        {
            _cachedClips = new short[]?[3];
            _cachedPackId = cfg.PackId;
            _cachedCustomFolder = cfg.CustomFolder;
        }

        int idx = (int)cue;
        if ((uint)idx >= 3u) idx = 0;
        var existing = _cachedClips[idx];
        if (existing is not null) return existing;

        short[]? loaded = null;
        if (string.Equals(cfg.PackId, UiSoundPackIds.Custom, StringComparison.Ordinal))
            loaded = UiSoundWavLoader.TryLoadFromFolder(cfg.CustomFolder, cue);

        loaded ??= UiSoundSynthesizer.Synthesize(cfg.PackId, cue);
        _cachedClips[idx] = loaded;
        return loaded;
    }

    private WaveOutVoice? AcquireVoiceLocked()
    {
        // 1. Prefer an already-open idle voice (0 open latency, 0 allocation).
        for (int i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].IsOpen && _voices[i].IsDone)
                return _voices[i];
        }

        // 2. Open a closed voice lazily for overlapping playback.
        for (int i = 0; i < _voices.Length; i++)
        {
            if (!_voices[i].IsOpen)
                return _voices[i].TryOpen() ? _voices[i] : null;
        }

        // 3. All 3 voices are actively playing (e.g. long custom WAVs): steal the oldest voice cleanly.
        WaveOutVoice oldest = _voices[0];
        for (int i = 1; i < _voices.Length; i++)
        {
            if (_voices[i].LastUseSequence < oldest.LastUseSequence)
                oldest = _voices[i];
        }
        oldest.ResetPlayback();
        return oldest;
    }

    private void ArmIdleTimerLocked()
    {
        _idleTimer ??= new Timer(static state => ((UiSoundService)state!).OnIdleTimerTick(),
            this, Timeout.Infinite, Timeout.Infinite);
        _idleTimer.Change(IdleReleaseMs, Timeout.Infinite);
    }

    private void OnIdleTimerTick()
    {
        if (_disposed) return;
        lock (_engineGate)
        {
            if (_disposed) return;
            double idleMs = (Stopwatch.GetTimestamp() - _lastPlaybackTicks) * 1000.0 / Stopwatch.Frequency;
            if (_active && idleMs < IdleReleaseMs - 250)
            {
                int remaining = (int)Math.Ceiling(IdleReleaseMs - idleMs);
                _idleTimer?.Change(Math.Max(250, remaining), Timeout.Infinite);
                return;
            }
            DisposeTimersLocked();
            CloseAllVoicesLocked();
            ClearClipCacheLocked();
        }
    }

    private void OnPreviewSecondTick()
    {
        if (_active && !_disposed
            && Volatile.Read(ref _previewGeneration) == Volatile.Read(ref _scheduledPreviewGeneration))
            EnqueuePlay(UiSoundCue.Confirm, bypassThrottle: true);
    }

    private void DisposeTimersLocked()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
        _previewSecondTimer?.Dispose();
        _previewSecondTimer = null;
    }

    private void CloseAllVoicesLocked()
    {
        for (int i = 0; i < _voices.Length; i++)
            _voices[i].Close();
    }

    private void ClearClipCacheLocked()
    {
        _cachedClips = null;
        _cachedPackId = null;
        _cachedCustomFolder = null;
    }

    private sealed class WorkerItem(UiSoundService owner) : IThreadPoolWorkItem
    {
        public void Execute() => owner.ProcessWork();
    }

    // ---- Shared-mode Win32 waveOut voice ----

    private sealed class WaveOutVoice
    {
        private static readonly int WaveHdrSize = Marshal.SizeOf<WaveHdr>();
        private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwFlags));
        private static readonly WaveFormatEx SharedFormat = new()
        {
            wFormatTag = 1, // WAVE_FORMAT_PCM
            nChannels = 1,
            nSamplesPerSec = UiSoundSynthesizer.SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = UiSoundSynthesizer.SampleRate * 2,
            cbSize = 0
        };

        private nint _handle;
        private nint _hdrPtr;
        private short[]? _pcm;
        private GCHandle _pcmHandle;
        private bool _prepared;
        private bool _hasSubmitted;

        internal bool IsOpen => _handle != 0;
        internal long LastUseSequence { get; private set; }

        internal bool IsDone
        {
            get
            {
                if (_handle == 0 || _hdrPtr == 0) return true;
                if (!_hasSubmitted) return true;
                uint flags = (uint)Marshal.ReadInt32(_hdrPtr, FlagsOffset);
                return (flags & WhdrDone) != 0;
            }
        }

        internal bool TryOpen()
        {
            if (_handle != 0) return true;
            try
            {
                var format = SharedFormat;
                uint mm = NativeMethods.waveOutOpen(out nint hWaveOut, WaveMapper, in format, 0, 0, CallbackNull);
                if (mm != 0 || hWaveOut == 0) return false;

                _handle = hWaveOut;
                _hdrPtr = Marshal.AllocHGlobal(WaveHdrSize);
                ZeroHeader(_hdrPtr);
                _prepared = false;
                _hasSubmitted = false;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or OutOfMemoryException)
            {
                Close();
                return false;
            }
        }

        internal void ResetPlayback()
        {
            if (_handle == 0) return;
            try
            {
                _ = NativeMethods.waveOutReset(_handle);
                UnprepareLocked();
                _hasSubmitted = false;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
            {
                Close();
            }
        }

        internal bool Play(ReadOnlySpan<short> sourcePcm, double volume, double pitchRatio, long useSequence)
        {
            if (_handle == 0 || _hdrPtr == 0) return false;
            try
            {
                UnprepareLocked();

                int maxOutSamples = (int)Math.Ceiling(sourcePcm.Length / Math.Clamp(pitchRatio, 0.90, 1.10)) + 2;
                EnsureBufferCapacity(maxOutSamples);
                if (_pcm is null || !_pcmHandle.IsAllocated) return false;

                int written = UiSoundSynthesizer.RenderScaledPcm(sourcePcm, _pcm.AsSpan(), volume, pitchRatio);
                if (written <= 0) return false;

                var hdr = new WaveHdr
                {
                    lpData = _pcmHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)(written * sizeof(short)),
                    dwBytesRecorded = 0,
                    dwUser = 0,
                    dwFlags = 0,
                    dwLoops = 0,
                    lpNext = 0,
                    reserved = 0
                };
                Marshal.StructureToPtr<WaveHdr>(hdr, _hdrPtr, fDeleteOld: false);

                uint prep = NativeMethods.waveOutPrepareHeader(_handle, _hdrPtr, (uint)WaveHdrSize);
                if (prep != 0)
                {
                    Close();
                    return false;
                }
                _prepared = true;

                uint write = NativeMethods.waveOutWrite(_handle, _hdrPtr, (uint)WaveHdrSize);
                if (write != 0)
                {
                    UnprepareLocked();
                    Close();
                    return false;
                }

                _hasSubmitted = true;
                LastUseSequence = useSequence;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
            {
                Close();
                return false;
            }
        }

        internal void Close()
        {
            nint h = _handle;
            _handle = 0;
            if (h != 0)
            {
                try
                {
                    _ = NativeMethods.waveOutReset(h);
                    if (_prepared && _hdrPtr != 0)
                        _ = NativeMethods.waveOutUnprepareHeader(h, _hdrPtr, (uint)WaveHdrSize);
                    _ = NativeMethods.waveOutClose(h);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
                {
                    // Safe teardown on missing/broken audio drivers.
                }
            }

            _prepared = false;
            _hasSubmitted = false;

            if (_hdrPtr != 0)
            {
                Marshal.FreeHGlobal(_hdrPtr);
                _hdrPtr = 0;
            }
            if (_pcmHandle.IsAllocated)
                _pcmHandle.Free();
            _pcm = null;
        }

        private void UnprepareLocked()
        {
            if (!_prepared || _handle == 0 || _hdrPtr == 0) return;
            uint flags = (uint)Marshal.ReadInt32(_hdrPtr, FlagsOffset);
            if ((flags & WhdrPrepared) != 0)
            {
                uint err = NativeMethods.waveOutUnprepareHeader(_handle, _hdrPtr, (uint)WaveHdrSize);
                if (err != 0)
                {
                    _ = NativeMethods.waveOutReset(_handle);
                    _ = NativeMethods.waveOutUnprepareHeader(_handle, _hdrPtr, (uint)WaveHdrSize);
                }
            }
            _prepared = false;
        }

        private void EnsureBufferCapacity(int requiredSamples)
        {
            if (_pcm is not null && _pcm.Length >= requiredSamples && _pcmHandle.IsAllocated)
                return;

            if (_pcmHandle.IsAllocated)
                _pcmHandle.Free();

            int nextSize = Math.Max(DefaultVoiceBufferSamples, requiredSamples);
            _pcm = new short[nextSize];
            _pcmHandle = GCHandle.Alloc(_pcm, GCHandleType.Pinned);
        }

        private static void ZeroHeader(nint ptr)
        {
            for (int i = 0; i < WaveHdrSize; i++)
                Marshal.WriteByte(ptr, i, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    private static class NativeMethods
    {
        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutOpen(
            out nint phwo,
            uint uDeviceID,
            in WaveFormatEx pwfx,
            nint dwCallback,
            nint dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutWrite(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutReset(nint hwo);

        [DllImport("winmm.dll", SetLastError = false)]
        internal static extern uint waveOutClose(nint hwo);
    }
}
