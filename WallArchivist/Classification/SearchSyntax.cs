namespace WallArchivist.Classification;

/// <summary>Keep quotes and signs intact until the caller interprets fields or rewrites an entity.</summary>
internal static class SearchSyntax
{
    internal static bool IsMinus(char ch) => ch is '-' or '－';

    internal static bool IsQuote(char ch) => ch is '"' or '“' or '”' or '「' or '」' or '＂';

    internal static bool HasQuotes(string text) => text.IndexOfAny(['"', '“', '”', '「', '」', '＂']) >= 0;

    internal static bool TryGetClosingQuote(char ch, out char closing)
    {
        closing = ch switch
        {
            '"' => '"',
            '＂' => '＂',
            '“' => '”',
            '「' => '」',
            _ => '\0'
        };
        return closing != '\0';
    }

    public static bool IsNegative(string token) => token.Length > 1 && IsMinus(token[0]) && !IsMinus(token[1]);

    internal static string NormalizeTokenOperators(string token)
    {
        bool hasFullwidthMinus = token.Length > 1 && token[0] == '－' && !IsMinus(token[1]);
        bool hasImeQuote = token.IndexOfAny(['“', '”', '「', '」', '＂']) >= 0;
        if (!hasFullwidthMinus && !hasImeQuote)
            return token;

        return string.Create(token.Length, (token, hasFullwidthMinus), static (dst, state) =>
        {
            string src = state.token;
            for (int i = 0; i < src.Length; i++)
            {
                char ch = src[i];
                if (i == 0 && state.hasFullwidthMinus)
                    dst[i] = '-';
                else if (ch is '“' or '”' or '「' or '」' or '＂')
                    dst[i] = '"';
                else
                    dst[i] = ch;
            }
        });
    }

    public static List<string[]> Branches(string raw, int limit = int.MaxValue)
    {
        List<string[]> branches = [];
        List<string> branch = [];
        char closeQuote = '\0';
        int start = 0;
        for (int i = 0; i <= raw.Length; i++)
        {
            bool end = i == raw.Length;
            char ch = end ? '\0' : raw[i];
            if (!end)
            {
                if (closeQuote != '\0')
                {
                    if (ch == closeQuote) closeQuote = '\0';
                }
                else if (TryGetClosingQuote(ch, out char closing))
                {
                    closeQuote = closing;
                }
            }
            bool quoted = closeQuote != '\0';
            bool split = !quoted && ch is '|' or '｜' or ',' or '，' or '、' or '；';
            if (!end && !split && (quoted || !char.IsWhiteSpace(ch))) continue;
            if (start < i)
            {
                string token = NormalizeTokenOperators(raw[start..i]);
                if (token.Equals("OR", StringComparison.OrdinalIgnoreCase)) split = true;
                else branch.Add(token);
            }
            if ((split || end) && branch.Count > 0)
            {
                branches.Add(branch.ToArray());
                if (branches.Count == limit) break;
                branch.Clear();
            }
            start = i + 1;
        }
        return branches;
    }
}
