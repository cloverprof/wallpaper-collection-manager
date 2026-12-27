using System.Text.RegularExpressions;

namespace WallArchivist.ClassificationChecks;

/// <summary>
/// Regression guard for the Windows.Graphics.dll+0x57586 (0xC0000005, WER bucket 2164421879730239188)
/// crash triggered when C# forwards a <see cref="CancellationToken"/> to WinRT WIC async operations
/// via <c>.AsTask(token)</c>. Calling <c>IAsyncOperation&lt;PixelDataProvider&gt;.Cancel()</c> causes
/// <c>Windows.Graphics.dll</c>'s pixel pipeline worker to bail early with <c>S_OK</c> while leaving
/// the <c>PixelDataProvider</c> pointer NULL, immediately crashing on <c>QueryInterface(IPixelDataProvider)</c>,
/// and also risks disposing <c>using var ras</c> while SHCore's WIC worker is still unwinding.
/// </summary>
internal static partial class WicImagingCancelRaceChecks
{
    public static void Run(Action<bool, string> check)
    {
        // Self-tests: balanced-paren scanner must catch single-line, multi-line, and nested-paren calls
        // while allowing parameterless .AsTask() and ignoring comments/strings.
        const string positiveSample = """
            // frame.GetPixelDataAsync(a).AsTask(token);
            /* BitmapDecoder.CreateAsync(ras).AsTask(ct); */
            const string s = "decoder.GetPixelDataAsync(x).AsTask(token)";
            var d = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras).AsTask(token);
            var f = await d.GetFrameAsync(0)
                .AsTask(ct);
            var p = await f.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                new BitmapTransform { ScaledWidth = Math.Min(32u, w) },
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);
            var sb = await f.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8).AsTask(token);
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream).AsTask(ct);
            await enc.FlushAsync().AsTask(ct);
            await bmp.SetSourceAsync(stream).AsTask(token);
            """;
        int[] positiveHits = FindCanceledWinRtImagingCalls(positiveSample);
        check(positiveHits.Length == 7
            && positiveHits[0] == 4
            && positiveHits[1] == 5
            && positiveHits[2] == 7
            && positiveHits[3] == 11
            && positiveHits[4] == 12
            && positiveHits[5] == 13
            && positiveHits[6] == 14,
            $"WIC/SetSource cancel-race scanner catches all 7 forbidden .AsTask(token) patterns (found [{string.Join(",", positiveHits)}])");

        const string safeSample = """"
            string raw = """
                frame.GetPixelDataAsync(x).AsTask(token)
            """;
            var d = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras).AsTask().ConfigureAwait(false);
            var f = await d.GetFrameAsync(0);
            var p = await f.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                new BitmapTransform { ScaledWidth = Math.Min(32u, w) }).AsTask().ConfigureAwait(false);
            var sb = await f.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8).AsTask().ConfigureAwait(false);
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream).AsTask().ConfigureAwait(false);
            await enc.FlushAsync().AsTask().ConfigureAwait(false);
            await bmp.SetSourceAsync(stream);
            """";
        check(FindCanceledWinRtImagingCalls(safeSample).Length == 0,
            "WIC cancel-race scanner allows parameterless .AsTask() and ignores raw strings");

        string appDir = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        var violations = new List<string>();
        int scannedFiles = 0;
        foreach (string file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(appDir, file);
            string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(static s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                continue;

            scannedFiles++;
            string source = File.ReadAllText(file);
            foreach (int line in FindCanceledWinRtImagingCalls(source))
                violations.Add($"{relative.Replace('\\', '/')}:{line}");
        }

        check(scannedFiles > 0, "WIC cancel-race guard scanned WallArchivist production .cs files");
        check(violations.Count == 0,
            violations.Count == 0
                ? $"Zero WinRT WIC .AsTask(token) calls across {scannedFiles} production .cs files"
                : "Forbidden WinRT WIC .AsTask(token) calls found: " + string.Join(", ", violations));

        // Verify key decode call sites still check cancellation cooperatively around uncancelled WinRT WIC awaits.
        string[] guardedSites =
        [
            "Services/ImageCacheService.cs",
            "Services/ScreenshotOcrService.cs",
            "Views/MonitorFramingCanvas.cs",
            "Views/WallpaperConfigPanel.cs",
            "Views/RandomPickDeckWindow.xaml.cs",
            "Views/SimilarWallpapersWindow.Cards.cs",
            "Views/UsageStatsWindow.cs",
            "Views/WallpaperHdExportWindow.xaml.cs",
            "Views/WallpaperNamingDialog.Preview.cs",
            "Views/WallpaperSetsView.Visuals.cs",
            "Views/MainPage.QuickLook.cs"
        ];
        foreach (string site in guardedSites)
        {
            string fullPath = Path.Combine(appDir, site.Replace('/', Path.DirectorySeparatorChar));
            string src = File.ReadAllText(fullPath);
            bool hasCoopCheck = src.Contains("ThrowIfCancellationRequested()", StringComparison.Ordinal)
                || src.Contains("IsCancellationRequested", StringComparison.Ordinal);
            check(hasCoopCheck, $"{site} preserves cooperative cancellation checks around WinRT WIC awaits");
        }
    }

    internal static int[] FindCanceledWinRtImagingCalls(string source)
    {
        string code = NativeImageStreamGuardChecks.StripCommentsAndStrings(source);
        var matches = WinRtImagingCallStartPattern().Matches(code);
        if (matches.Count == 0)
            return [];

        var lines = new List<int>();
        foreach (Match match in matches)
        {
            int openParen = match.Index + match.Length - 1;
            int closeParen = FindMatchingParen(code, openParen);
            if (closeParen < 0)
                continue;

            int pos = SkipWhitespace(code, closeParen + 1);
            if (pos >= code.Length || code[pos] != '.')
                continue;
            pos = SkipWhitespace(code, pos + 1);
            if (!code.AsSpan(pos).StartsWith("AsTask", StringComparison.Ordinal))
                continue;
            pos = SkipWhitespace(code, pos + "AsTask".Length);
            if (pos >= code.Length || code[pos] != '(')
                continue;
            int asTaskClose = FindMatchingParen(code, pos);
            if (asTaskClose < 0)
                continue;

            // Any non-whitespace argument inside .AsTask(...) forwards a CancellationToken / IProgress
            // to native WinRT IAsyncOperation.Cancel() — forbid it on Windows.Graphics.Imaging calls.
            ReadOnlySpan<char> innerArgs = code.AsSpan(pos + 1, asTaskClose - pos - 1).Trim();
            if (!innerArgs.IsEmpty)
                lines.Add(CountLineNumber(code, match.Index));
        }

        return [.. lines];
    }

    private static int FindMatchingParen(string text, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
        return index;
    }

    private static int CountLineNumber(string text, int index)
    {
        int line = 1;
        for (int i = 0; i < index; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    [GeneratedRegex(@"(?:BitmapDecoder\s*\.\s*CreateAsync|BitmapEncoder\s*\.\s*CreateAsync|\.\s*GetFrameAsync|\.\s*GetPixelDataAsync|\.\s*GetSoftwareBitmapAsync|\.\s*FlushAsync|\.\s*SetSourceAsync)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex WinRtImagingCallStartPattern();
}
