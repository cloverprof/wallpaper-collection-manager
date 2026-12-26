namespace WallArchivist.Classification;

/// <summary>Keep quotes and signs intact until the caller interprets fields or rewrites an entity.</summary>
internal static class SearchSyntax
{
    public static bool IsNegative(string token) => token.Length > 1 && token[0] == '-' && token[1] != '-';

    public static List<string[]> Branches(string raw, int limit = int.MaxValue)
    {
        List<string[]> branches = [];
        List<string> branch = [];
        bool quoted = false;
        int start = 0;
        for (int i = 0; i <= raw.Length; i++)
        {
            bool end = i == raw.Length;
            char ch = end ? '\0' : raw[i];
            if (ch == '"') quoted = !quoted;
            bool split = !quoted && ch is '|' or ',' or '，';
            if (!end && !split && (quoted || !char.IsWhiteSpace(ch))) continue;
            if (start < i)
            {
                string token = raw[start..i];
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
