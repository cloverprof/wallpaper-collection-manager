namespace WallArchivist.ClassificationChecks;

using WallArchivist.Services;

internal static class ImageCacheShutdownChecks
{
    public static void Run(Action<bool, string> check)
    {
        var guard = new ImageCacheShutdownGuard();
        check(guard.CanStartDecode && !guard.IsPaused && !guard.IsShutdown,
            "ImageCacheShutdownGuard starts open for decodes");

        using (var lease0 = guard.TryEnterDecode())
        {
            check(lease0 is not null && lease0.Generation == 0 && !lease0.Token.IsCancellationRequested,
                "Active decode lease matches initial generation with live token");
            check(guard.IsCurrent(lease0!.Generation), "Initial generation is current while unpaused");

            check(guard.SetPaused(true), "SetPaused(true) transitions state");
            check(!guard.SetPaused(true), "Duplicate SetPaused(true) is a no-op");
            check(guard.IsPaused && !guard.CanStartDecode, "Paused guard blocks new decodes");
            check(lease0.Token.IsCancellationRequested, "SetPaused(true) cancels in-flight decode token immediately");
            check(!guard.IsCurrent(lease0.Generation), "Old generation is invalidated on pause");
            check(guard.TryEnterDecode() is null, "TryEnterDecode returns null while paused");
        }

        check(guard.SetPaused(false), "SetPaused(false) resumes guard");
        check(!guard.IsPaused && guard.CanStartDecode, "Resumed guard allows decodes again");
        check(!guard.IsCurrent(0), "Generation 0 stays invalid after resume");

        using (var lease1 = guard.TryEnterDecode())
        {
            check(lease1 is not null && lease1.Generation > 0 && !lease1.Token.IsCancellationRequested,
                "Resumed decode lease uses strictly newer generation");
            int nextGen = guard.ResetGeneration();
            check(nextGen > lease1!.Generation, "ResetGeneration advances generation monotonically");
            check(lease1.Token.IsCancellationRequested, "ResetGeneration cancels previous generation token");
            check(!guard.IsCurrent(lease1.Generation) && guard.IsCurrent(nextGen),
                "Only newest generation remains valid after reset");
        }

        // Verify Shutdown is permanent, cancels active tokens, and cannot be resumed.
        var activeOnShutdown = guard.TryEnterDecode();
        check(activeOnShutdown is not null && !activeOnShutdown.Token.IsCancellationRequested,
            "Decode lease acquired prior to shutdown");
        check(guard.Shutdown(), "First Shutdown transitions state");
        check(!guard.Shutdown(), "Second Shutdown is idempotent");
        check(guard.IsShutdown && guard.IsPaused && !guard.CanStartDecode, "Shutdown sets permanent closed state");
        check(activeOnShutdown!.Token.IsCancellationRequested, "Shutdown cancels in-flight decode token");
        check(!guard.IsCurrent(activeOnShutdown.Generation), "In-flight generation rejected after shutdown");
        check(!guard.SetPaused(false), "SetPaused(false) cannot reopen guard after shutdown");
        check(!guard.CanStartDecode && guard.TryEnterDecode() is null, "Shutdown permanently blocks new decodes");
        activeOnShutdown.Dispose();

        // Stress test concurrent lease enter/dispose vs reset/pause/shutdown without ObjectDisposedException.
        bool stressOk = true;
        for (int round = 0; round < 50; round++)
        {
            var g = new ImageCacheShutdownGuard();
            var tasks = new Task[6];
            for (int t = 0; t < 4; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    try
                    {
                        for (int i = 0; i < 40; i++)
                        {
                            using var lease = g.TryEnterDecode();
                            if (lease is null) continue;
                            _ = lease.Token.IsCancellationRequested;
                            _ = g.IsCurrent(lease.Generation);
                        }
                    }
                    catch { stressOk = false; }
                });
            }
            tasks[4] = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 20; i++)
                    {
                        g.ResetGeneration();
                        g.SetPaused(i % 2 == 0);
                    }
                }
                catch { stressOk = false; }
            });
            tasks[5] = Task.Run(() =>
            {
                try
                {
                    Thread.Yield();
                    g.Shutdown();
                }
                catch { stressOk = false; }
            });
            Task.WaitAll(tasks);
            if (!g.IsShutdown || g.TryEnterDecode() is not null) stressOk = false;
        }
        check(stressOk, "ImageCacheShutdownGuard handles concurrent reset/pause/shutdown without races or ODE");
    }
}
