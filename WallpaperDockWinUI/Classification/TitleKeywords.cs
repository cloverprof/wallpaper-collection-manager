using System.Text.RegularExpressions;

namespace WallpaperDockWinUI.Classification;

internal static partial class TitleKeywords
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "4k", "2k", "8k", "hd", "uhd", "fhd", "1080p", "1440p", "2160p", "60fps", "120fps",
        "the", "and", "with", "for", "wallpaper", "wallpapers", "version", "animated", "anime",
        "dynamic", "official", "video", "live", "loop", "cover", "bgm", "v1", "v2",
        "动态", "动态壁纸", "壁纸", "超清", "高清", "自制", "版本", "界面", "可交互",
        "アニメ", "壁紙", "高画質"
    };

    public static string[] Collect(IEnumerable<string> titles, int limit = 400)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var title in titles)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var matches = Words().Matches(title);
            for (int i = 0; i < matches.Count; i++)
            {
                var word = matches[i];
                if (word.Length < 2 || StopWords.Contains(word.Value)) continue;
                if (char.IsAscii(word.Value[0]))
                {
                    if (word.Value.Any(char.IsAsciiLetter)) seen.Add(word.Value);
                    if (i + 1 < matches.Count && word.Index + word.Length + 1 == matches[i + 1].Index
                        && char.IsAscii(matches[i + 1].Value[0]) && !StopWords.Contains(matches[i + 1].Value))
                        seen.Add(word.Value + " " + matches[i + 1].Value);
                    continue;
                }
                if (word.Length <= 18) seen.Add(word.Value);
                for (int start = 0; start < word.Length; start++)
                    for (int length = 2; length <= 6 && start + length <= word.Length; length++)
                        seen.Add(word.Value.Substring(start, length));
            }

            foreach (var word in seen)
                if (!StopWords.Contains(word)) counts[word] = counts.GetValueOrDefault(word) + 1;
        }

        var ordered = counts.Where(pair => pair.Value >= 2)
            .OrderByDescending(pair => pair.Value * Math.Min(pair.Key.Length, 8))
            .ThenByDescending(pair => pair.Key.Length)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal);
        var selected = new List<KeyValuePair<string, int>>();
        foreach (var pair in ordered)
        {
            if (selected.Any(other => other.Value == pair.Value && other.Key.Contains(pair.Key, StringComparison.Ordinal)))
                continue;
            selected.Add(pair);
            if (selected.Count == limit) break;
        }
        return selected.Select(pair => pair.Key).ToArray();
    }

    [GeneratedRegex("[a-z0-9]+|[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]+|[^\u0000-\u007f\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af ]+")]
    private static partial Regex Words();
}
