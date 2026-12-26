using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class WorkshopAliasIndex
{
    private enum LookupKind { Exact, Compact, Token, Prefix }

    private readonly record struct Hits(int LocalWork, int PackWork, int LocalChar, int PackChar)
    {
        public bool Any => LocalWork >= 0 || PackWork >= 0 || LocalChar >= 0 || PackChar >= 0;
    }

    private static Hits Lookup(CompiledLayer local, CompiledLayer pack, string key, LookupKind kind) => new(
        local.WorkKeyToIndices.Find(key, kind), pack.WorkKeyToIndices.Find(key, kind),
        local.CharKeyToIndices.Find(key, kind), pack.CharKeyToIndices.Find(key, kind));

    private static bool IsNameToken(ReadOnlySpan<char> key) =>
        key.Length >= 4 && !key.ContainsAnyExceptInRange('a', 'z')
        && key is not ("with" or "from" or "into" or "that" or "this" or "your" or "another"
            or "night" or "star" or "stars" or "sky" or "moon" or "rain" or "snow" or "sunset"
            or "blue" or "black" or "white" or "dark" or "light" or "pink" or "green" or "gold"
            or "love" or "girl" or "girls" or "boys" or "world" or "project" or "fantasy"
            or "game" or "games" or "series" or "anime" or "movie" or "season" or "live"
            or "rock" or "school" or "summer" or "winter" or "spring" or "fall" or "music"
            or "wallpaper" or "animated" or "swimsuit" or "version" or "alter" or "nsfw");

    // One flat posting per spelling. Equal keys are contiguous, so even homonyms need no lists.
    private readonly record struct Posting(string Key, int Index, int Popularity) : IComparable<Posting>
    {
        public int CompareTo(Posting other)
        {
            int cmp = string.CompareOrdinal(Key, other.Key);
            if (cmp != 0) return cmp;
            cmp = other.Popularity.CompareTo(Popularity);
            return cmp != 0 ? cmp : Index.CompareTo(other.Index);
        }
    }

    // Secondary keys are slices of the primary table, not thousands of new strings.
    private readonly record struct Slice(int Name, ushort Start, ushort Length)
    {
        internal ReadOnlySpan<char> Text(Posting[] names) => names[Name].Key.AsSpan(Start, Length);
    }

    private sealed class PostingBuilder(int initialCapacity)
    {
        private readonly List<Posting> _names = new(initialCapacity);

        public void Add(string raw, int index, int popularity)
        {
            string key = TextKey.Normalize(raw);
            if (key.Length > 0) _names.Add(new(key == raw ? raw : key, index, popularity));
        }

        public PostingIndex Freeze()
        {
            _names.Sort();
            var names = _names.ToArray();
            List<Slice> compact = [], tokens = [];
            for (int i = 0; i < names.Length; i++)
            {
                string key = names[i].Key;
                if (key.Length > ushort.MaxValue || !key.Contains(' ')) continue;
                compact.Add(new(i, 0, (ushort)key.Length));
                foreach (var range in key.AsSpan().Split(' '))
                {
                    var token = key.AsSpan(range);
                    if (IsNameToken(token))
                        tokens.Add(new(i, (ushort)range.Start.Value, (ushort)token.Length));
                }
            }
            int Compare(Slice a, Slice b)
            {
                int diff = CompareCompact(a.Text(names), b.Text(names));
                if (diff != 0) return diff;
                diff = names[b.Name].Popularity.CompareTo(names[a.Name].Popularity);
                return diff != 0 ? diff : a.Name.CompareTo(b.Name);
            }
            compact.Sort(Compare);
            tokens.Sort(Compare);
            return new(names, compact.ToArray(), tokens.ToArray());
        }
    }

    private static int CompareCompact(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && a[i] == ' ') i++;
            while (j < b.Length && b[j] == ' ') j++;
            if (i == a.Length || j == b.Length) return (a.Length - i) - (b.Length - j);
            int diff = a[i++] - b[j++];
            if (diff != 0) return diff;
        }
    }

    private sealed class PostingIndex(Posting[] names, Slice[] compact, Slice[] tokens)
    {
        public static readonly PostingIndex Empty = new([], [], []);

        public int FindCounterpart(string name, ReadOnlySpan<string> aliases)
        {
            if (names.Length == 0) return -1;
            int index = Find(TextKey.Normalize(name), LookupKind.Exact);
            foreach (string alias in aliases)
            {
                if (index >= 0) break;
                index = Find(TextKey.Normalize(alias), LookupKind.Exact);
            }
            return index;
        }

        public int Find(string key, LookupKind kind)
        {
            var slices = kind switch
            {
                LookupKind.Token => tokens,
                LookupKind.Compact => compact,
                _ => null
            };
            int length = slices?.Length ?? names.Length;
            int lo = 0, hi = length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int cmp = slices is null ? string.CompareOrdinal(names[mid].Key, key)
                    : CompareCompact(slices[mid].Text(names), key);
                if (cmp < 0) lo = mid + 1;
                else hi = mid;
            }
            if (lo == length) return -1;
            if (slices is not null)
                return CompareCompact(slices[lo].Text(names), key) == 0 ? names[slices[lo].Name].Index : -1;
            if (names[lo].Key == key) return names[lo].Index;
            if (kind != LookupKind.Prefix) return -1;

            // Scan just the prefix interval. Ordinal order breaks popularity and length ties.
            int best = -1;
            for (int i = lo; i < names.Length && names[i].Key.StartsWith(key, StringComparison.Ordinal); i++)
            {
                if (best < 0 || names[i].Popularity > names[best].Popularity
                    || (names[i].Popularity == names[best].Popularity && names[i].Key.Length < names[best].Key.Length))
                    best = i;
            }
            return best < 0 ? -1 : names[best].Index;
        }
    }
}
