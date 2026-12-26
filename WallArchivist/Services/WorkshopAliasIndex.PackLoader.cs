using System.Buffers;
using System.Collections.Frozen;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class WorkshopAliasIndex
{
    private CompiledLayer EnsureLocalLayer(ClassificationRules? rules)
    {
        if (rules is null)
            return CompiledLayer.Empty;

        lock (_localGate)
        {
            if (ReferenceEquals(rules, _cachedLocalRulesRef))
                return _localOverlay;

            _localOverlay = CompileFromClassificationRules(rules);
            _cachedLocalRulesRef = rules;
            return _localOverlay;
        }
    }

    private CompiledLayer EnsureOfflinePackLoaded()
    {
        var existing = Volatile.Read(ref _offlinePack);
        if (existing is not null) return existing;

        lock (_packGate)
        {
            if (_offlinePack is not null) return _offlinePack;
            if (_offlinePackAttempted) return CompiledLayer.Empty;

            _offlinePackAttempted = true;
            try
            {
                using Stream? rawStream = _customPackStreamFactory is not null
                    ? _customPackStreamFactory()
                    : (File.Exists(_packPath)
                        ? new FileStream(_packPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan)
                        : null);

                if (rawStream is null)
                    return CompiledLayer.Empty;

                using var gzip = new GZipStream(rawStream, CompressionMode.Decompress, leaveOpen: false);
                _offlinePack = ParseOfflinePackStreaming(gzip);
                return _offlinePack;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"WorkshopAliasIndex offline pack load skipped: {ex.Message}");
                return CompiledLayer.Empty;
            }
        }
    }

    private static CompiledLayer CompileFromClassificationRules(ClassificationRules rules)
    {
        if (rules.Works is not { Length: > 0 })
            return CompiledLayer.Empty;

        var works = new List<WorkEntry>(rules.Works.Length);
        var chars = new List<CharEntry>(rules.Works.Length * 4);
        var workMap = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var charMap = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var workIdMap = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int wi = 0; wi < rules.Works.Length; wi++)
        {
            var w = rules.Works[wi];
            if (w is null || string.IsNullOrWhiteSpace(w.Name)) continue;

            int workIdx = works.Count;
            var charIndices = new List<int>(w.Characters?.Length ?? 0);

            if (w.Characters is { Length: > 0 })
            {
                for (int ci = 0; ci < w.Characters.Length; ci++)
                {
                    var ch = w.Characters[ci];
                    if (ch is null || string.IsNullOrWhiteSpace(ch.Name)) continue;

                    int charIdx = chars.Count;
                    string[] chAliases = ch.Aliases is { Length: > 0 } ? ch.Aliases : [];
                    int chPop = LocalRulePopularityBoost + Math.Max(0, 1000 - ci);
                    chars.Add(new CharEntry(
                        Id: $"{w.Id}/{ch.Id}",
                        WorkId: w.Id,
                        Name: ch.Name.Trim(),
                        Aliases: chAliases,
                        Popularity: chPop));
                    charIndices.Add(charIdx);

                    IndexKey(charMap, ch.Name, charIdx);
                    for (int ai = 0; ai < chAliases.Length; ai++)
                        IndexKey(charMap, chAliases[ai], charIdx);
                }
            }

            string[] workAliases = w.Aliases is { Length: > 0 } ? w.Aliases : [];
            int workPop = LocalRulePopularityBoost + charIndices.Count * 100;
            works.Add(new WorkEntry(
                Id: w.Id,
                Name: w.Name.Trim(),
                Aliases: workAliases,
                Popularity: workPop,
                CharacterIndices: charIndices.ToArray()));
            workIdMap[w.Id] = workIdx;

            IndexKey(workMap, w.Name, workIdx);
            for (int ai = 0; ai < workAliases.Length; ai++)
                IndexKey(workMap, workAliases[ai], workIdx);
        }

        return new CompiledLayer(
            works.ToArray(),
            chars.ToArray(),
            FreezePostingLists(workMap),
            FreezePostingLists(charMap),
            workIdMap.ToFrozenDictionary(StringComparer.Ordinal));
    }

    /// <summary>
    /// Streams JSON directly from <paramref name="decompressedStream"/> using a pooled 16 KB buffer
    /// and <see cref="Utf8JsonReader"/> so zero LOH strings or intermediate DTO trees are allocated.
    /// </summary>
    private static CompiledLayer ParseOfflinePackStreaming(Stream decompressedStream)
    {
        var rawWorks = new List<(string Id, string Name, string[] Aliases, int Pop)>(1024);
        var rawChars = new List<(string WorkId, string Name, string[] Aliases, int Pop)>(2048);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamReadBufferBytes);
        try
        {
            var state = new JsonReaderState(new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            int validBytes = 0;
            bool isFinalBlock = false;
            int version = 0;

            bool Refill(ref int consumed)
            {
                int remaining = validBytes - consumed;
                if (remaining > 0 && consumed > 0)
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                validBytes = remaining;
                consumed = 0;

                if (validBytes == buffer.Length)
                {
                    if (buffer.Length >= MaxStreamBufferBytes)
                        throw new InvalidDataException("WorkshopAliasPack token exceeded maximum non-LOH buffer size.");
                    int nextSize = Math.Min(MaxStreamBufferBytes, buffer.Length * 2);
                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, grown, 0, validBytes);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                int read = decompressedStream.Read(buffer, validBytes, buffer.Length - validBytes);
                if (read == 0)
                {
                    isFinalBlock = true;
                    return validBytes > 0;
                }
                validBytes += read;
                return true;
            }

            int phase = 0; // 0=root, 1=in works array, 2=in chars array
            int objDepth = 0;
            string currentProp = "";
            string curId = "";
            string curWork = "";
            string curName = "";
            int curPop = 0;
            var curAliases = new List<string>(8);
            bool inAliasesArray = false;

            int consumedOffset = 0;
            while (!isFinalBlock || consumedOffset < validBytes)
            {
                if (consumedOffset == validBytes && !isFinalBlock)
                {
                    if (!Refill(ref consumedOffset))
                        break;
                }

                ProcessChunk(
                    buffer.AsSpan(consumedOffset, validBytes - consumedOffset),
                    isFinalBlock,
                    ref state,
                    ref phase,
                    ref objDepth,
                    ref currentProp,
                    ref curId,
                    ref curWork,
                    ref curName,
                    ref curPop,
                    curAliases,
                    ref inAliasesArray,
                    ref version,
                    rawWorks,
                    rawChars,
                    out int bytesConsumed,
                    out bool needMoreData);

                consumedOffset += bytesConsumed;

                if (needMoreData)
                {
                    if (isFinalBlock) break;
                    Refill(ref consumedOffset);
                }
                else if (bytesConsumed == 0 && isFinalBlock)
                {
                    break;
                }
            }

            if (version != 1)
                return CompiledLayer.Empty;

            return BuildCompiledPackLayer(rawWorks, rawChars);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ProcessChunk(
        ReadOnlySpan<byte> span,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref int phase,
        ref int objDepth,
        ref string currentProp,
        ref string curId,
        ref string curWork,
        ref string curName,
        ref int curPop,
        List<string> curAliases,
        ref bool inAliasesArray,
        ref int version,
        List<(string Id, string Name, string[] Aliases, int Pop)> rawWorks,
        List<(string WorkId, string Name, string[] Aliases, int Pop)> rawChars,
        out int bytesConsumed,
        out bool needMoreData)
    {
        var reader = new Utf8JsonReader(span, isFinalBlock, state);
        needMoreData = false;

        while (true)
        {
            if (!reader.Read())
            {
                needMoreData = !isFinalBlock;
                break;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    currentProp = reader.GetString() ?? "";
                    break;

                case JsonTokenType.Number:
                    if (phase == 0 && objDepth == 1 && currentProp == "v")
                        version = reader.GetInt32();
                    else if ((phase == 1 || phase == 2) && objDepth == 2 && currentProp == "p")
                        curPop = reader.GetInt32();
                    break;

                case JsonTokenType.StartArray:
                    if (phase == 0 && objDepth == 1)
                    {
                        if (currentProp == "w") phase = 1;
                        else if (currentProp == "c") phase = 2;
                    }
                    else if ((phase == 1 || phase == 2) && objDepth == 2 && currentProp == "a")
                    {
                        inAliasesArray = true;
                        curAliases.Clear();
                    }
                    break;

                case JsonTokenType.EndArray:
                    if (inAliasesArray)
                    {
                        inAliasesArray = false;
                    }
                    else if ((phase == 1 || phase == 2) && objDepth == 1)
                    {
                        phase = 0;
                    }
                    break;

                case JsonTokenType.StartObject:
                    objDepth++;
                    if ((phase == 1 || phase == 2) && objDepth == 2)
                    {
                        curId = "";
                        curWork = "";
                        curName = "";
                        curPop = 0;
                        curAliases.Clear();
                        inAliasesArray = false;
                    }
                    break;

                case JsonTokenType.EndObject:
                    if (phase == 1 && objDepth == 2)
                    {
                        if (curId.Length > 0 && curName.Length > 0)
                            rawWorks.Add((curId, curName, curAliases.Count > 0 ? curAliases.ToArray() : [], curPop));
                    }
                    else if (phase == 2 && objDepth == 2)
                    {
                        if (curName.Length > 0)
                            rawChars.Add((curWork, curName, curAliases.Count > 0 ? curAliases.ToArray() : [], curPop));
                    }
                    objDepth--;
                    break;

                case JsonTokenType.String:
                    if (inAliasesArray)
                    {
                        string? a = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(a))
                            curAliases.Add(a);
                    }
                    else if ((phase == 1 || phase == 2) && objDepth == 2)
                    {
                        string val = reader.GetString() ?? "";
                        if (currentProp == "id") curId = val;
                        else if (currentProp == "w") curWork = val;
                        else if (currentProp == "n") curName = val;
                    }
                    break;
            }
        }

        bytesConsumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
    }

    private static CompiledLayer BuildCompiledPackLayer(
        List<(string Id, string Name, string[] Aliases, int Pop)> rawWorks,
        List<(string WorkId, string Name, string[] Aliases, int Pop)> rawChars)
    {
        var workIdMap = new Dictionary<string, int>(rawWorks.Count, StringComparer.Ordinal);
        var workCharLists = new List<int>[rawWorks.Count];
        var workMap = new Dictionary<string, List<int>>(rawWorks.Count * 2, StringComparer.Ordinal);
        var charMap = new Dictionary<string, List<int>>(rawChars.Count * 2, StringComparer.Ordinal);

        for (int i = 0; i < rawWorks.Count; i++)
            workIdMap.TryAdd(rawWorks[i].Id, i);

        var chars = new CharEntry[rawChars.Count];
        for (int i = 0; i < rawChars.Count; i++)
        {
            var rc = rawChars[i];
            chars[i] = new CharEntry(
                Id: string.IsNullOrEmpty(rc.WorkId) ? $"pack/{i}" : $"{rc.WorkId}/{i}",
                WorkId: rc.WorkId,
                Name: rc.Name,
                Aliases: rc.Aliases,
                Popularity: rc.Pop);

            if (rc.WorkId.Length > 0 && workIdMap.TryGetValue(rc.WorkId, out int wIdx))
            {
                workCharLists[wIdx] ??= new List<int>(8);
                workCharLists[wIdx].Add(i);
            }

            IndexKey(charMap, rc.Name, i);
            for (int ai = 0; ai < rc.Aliases.Length; ai++)
                IndexKey(charMap, rc.Aliases[ai], i);
        }

        var works = new WorkEntry[rawWorks.Count];
        for (int i = 0; i < rawWorks.Count; i++)
        {
            var rw = rawWorks[i];
            int[] sortedCharIndices = [];
            if (workCharLists[i] is { Count: > 0 } cList)
            {
                cList.Sort((a, b) =>
                {
                    int popCmp = chars[b].Popularity.CompareTo(chars[a].Popularity);
                    return popCmp != 0 ? popCmp : string.CompareOrdinal(chars[a].Name, chars[b].Name);
                });
                sortedCharIndices = cList.ToArray();
            }

            works[i] = new WorkEntry(
                Id: rw.Id,
                Name: rw.Name,
                Aliases: rw.Aliases,
                Popularity: rw.Pop,
                CharacterIndices: sortedCharIndices);

            IndexKey(workMap, rw.Name, i);
            for (int ai = 0; ai < rw.Aliases.Length; ai++)
                IndexKey(workMap, rw.Aliases[ai], i);
        }

        return new CompiledLayer(
            works,
            chars,
            FreezePostingLists(workMap),
            FreezePostingLists(charMap),
            workIdMap.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static void IndexKey(Dictionary<string, List<int>> map, string? rawText, int index)
    {
        string key = TextKey.Normalize(rawText);
        if (key.Length == 0) return;
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<int>(1);
            map[key] = list;
        }
        if (!list.Contains(index))
            list.Add(index);
    }

    private static FrozenDictionary<string, int[]> FreezePostingLists(Dictionary<string, List<int>> source)
    {
        if (source.Count == 0) return FrozenDictionary<string, int[]>.Empty;
        var converted = new Dictionary<string, int[]>(source.Count, StringComparer.Ordinal);
        foreach (var (k, list) in source)
            converted[k] = list.ToArray();
        return converted.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string ResolveDefaultPackPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string candidate = Path.Combine(baseDir, DefaultAssetRelativePath);
        if (File.Exists(candidate)) return candidate;
        return Path.Combine(baseDir, "Assets", "WorkshopAliasPack.json.gz");
    }
}
