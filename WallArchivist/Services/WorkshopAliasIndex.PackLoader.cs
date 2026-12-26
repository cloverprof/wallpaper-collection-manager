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
        var aliasPool = new List<string>(rules.Works.Length * 8);
        var workCharPool = new List<int>(rules.Works.Length * 4);
        var workPostings = new PostingBuilder(rules.Works.Length * 2);
        var charPostings = new PostingBuilder(rules.Works.Length * 6);

        for (int wi = 0; wi < rules.Works.Length; wi++)
        {
            var w = rules.Works[wi];
            if (w is null || string.IsNullOrWhiteSpace(w.Name)) continue;

            int workIdx = works.Count;
            int charStart = workCharPool.Count;

            if (w.Characters is { Length: > 0 })
            {
                for (int ci = 0; ci < w.Characters.Length; ci++)
                {
                    var ch = w.Characters[ci];
                    if (ch is null || string.IsNullOrWhiteSpace(ch.Name)) continue;

                    int charIdx = chars.Count;
                    string chName = ch.Name.Trim();
                    int chAliasStart = aliasPool.Count;
                    if (ch.Aliases is { Length: > 0 })
                    {
                        for (int ai = 0; ai < ch.Aliases.Length; ai++)
                        {
                            string? a = ch.Aliases[ai];
                            if (!string.IsNullOrWhiteSpace(a))
                                aliasPool.Add(a);
                        }
                    }
                    int chAliasCount = aliasPool.Count - chAliasStart;
                    int chPop = LocalRulePopularityBoost + Math.Max(0, 1000 - ci);

                    chars.Add(new CharEntry(
                        Id: $"{w.Id}/{ch.Id}",
                        WorkIndex: workIdx,
                        Name: chName,
                        Popularity: chPop,
                        AliasStart: chAliasStart,
                        AliasCount: chAliasCount));
                    workCharPool.Add(charIdx);

                    charPostings.Add(chName, charIdx);
                    for (int ai = 0; ai < chAliasCount; ai++)
                        charPostings.Add(aliasPool[chAliasStart + ai], charIdx);
                }
            }

            string workName = w.Name.Trim();
            int workAliasStart = aliasPool.Count;
            if (w.Aliases is { Length: > 0 })
            {
                for (int ai = 0; ai < w.Aliases.Length; ai++)
                {
                    string? a = w.Aliases[ai];
                    if (!string.IsNullOrWhiteSpace(a))
                        aliasPool.Add(a);
                }
            }
            int workAliasCount = aliasPool.Count - workAliasStart;
            int workCharCount = workCharPool.Count - charStart;
            int workPop = LocalRulePopularityBoost + workCharCount * 100;

            works.Add(new WorkEntry(
                Id: w.Id,
                Name: workName,
                Popularity: workPop,
                AliasStart: workAliasStart,
                AliasCount: workAliasCount,
                CharStart: charStart,
                CharCount: workCharCount));

            workPostings.Add(workName, workIdx);
            for (int ai = 0; ai < workAliasCount; ai++)
                workPostings.Add(aliasPool[workAliasStart + ai], workIdx);
        }

        return new CompiledLayer(
            works.ToArray(),
            chars.ToArray(),
            aliasPool.ToArray(),
            workCharPool.ToArray(),
            workPostings.Freeze(),
            charPostings.Freeze());
    }

    /// <summary>
    /// Streams JSON directly from <paramref name="decompressedStream"/> using a pooled 16 KB buffer
    /// and <see cref="Utf8JsonReader"/> into flat struct &amp; alias pools so zero LOH strings,
    /// zero duplicate WorkId strings, and zero per-entry alias arrays are allocated.
    /// </summary>
    private static CompiledLayer ParseOfflinePackStreaming(Stream decompressedStream)
    {
        var rawWorks = new List<WorkEntry>(1800);
        var rawChars = new List<CharEntry>(6500);
        var aliasPool = new List<string>(15000);
        var workIdMap = new Dictionary<string, int>(1800, StringComparer.Ordinal);
        List<int>? deferredCharWorkSlots = null;
        List<string>? deferredCharWorkIds = null;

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
            int curAliasStart = 0;
            int curAliasCount = 0;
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
                    ref curAliasStart,
                    ref curAliasCount,
                    ref inAliasesArray,
                    ref version,
                    rawWorks,
                    rawChars,
                    aliasPool,
                    workIdMap,
                    ref deferredCharWorkSlots,
                    ref deferredCharWorkIds,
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

            if (deferredCharWorkSlots is not null && deferredCharWorkIds is not null)
            {
                for (int i = 0; i < deferredCharWorkSlots.Count; i++)
                {
                    if (workIdMap.TryGetValue(deferredCharWorkIds[i], out int wIdx))
                    {
                        int cSlot = deferredCharWorkSlots[i];
                        rawChars[cSlot] = rawChars[cSlot] with { WorkIndex = wIdx };
                    }
                }
            }

            return BuildCompiledPackLayer(rawWorks, rawChars, aliasPool);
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
        ref int curAliasStart,
        ref int curAliasCount,
        ref bool inAliasesArray,
        ref int version,
        List<WorkEntry> rawWorks,
        List<CharEntry> rawChars,
        List<string> aliasPool,
        Dictionary<string, int> workIdMap,
        ref List<int>? deferredCharWorkSlots,
        ref List<string>? deferredCharWorkIds,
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
                        curAliasStart = aliasPool.Count;
                        curAliasCount = 0;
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
                        curAliasStart = aliasPool.Count;
                        curAliasCount = 0;
                        inAliasesArray = false;
                    }
                    break;

                case JsonTokenType.EndObject:
                    if (phase == 1 && objDepth == 2)
                    {
                        if (curId.Length > 0 && curName.Length > 0)
                        {
                            int wIdx = rawWorks.Count;
                            workIdMap.TryAdd(curId, wIdx);
                            rawWorks.Add(new WorkEntry(curId, curName, curPop, curAliasStart, curAliasCount, 0, 0));
                        }
                        else if (curAliasCount > 0)
                        {
                            aliasPool.RemoveRange(curAliasStart, curAliasCount);
                        }
                    }
                    else if (phase == 2 && objDepth == 2)
                    {
                        if (curName.Length > 0)
                        {
                            int wIdx = -1;
                            if (curWork.Length > 0 && !workIdMap.TryGetValue(curWork, out wIdx))
                            {
                                wIdx = -1;
                                deferredCharWorkSlots ??= new List<int>(16);
                                deferredCharWorkIds ??= new List<string>(16);
                                deferredCharWorkSlots.Add(rawChars.Count);
                                deferredCharWorkIds.Add(curWork);
                            }
                            rawChars.Add(new CharEntry(null, wIdx, curName, curPop, curAliasStart, curAliasCount));
                        }
                        else if (curAliasCount > 0)
                        {
                            aliasPool.RemoveRange(curAliasStart, curAliasCount);
                        }
                    }
                    objDepth--;
                    break;

                case JsonTokenType.String:
                    if (inAliasesArray)
                    {
                        string? a = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(a))
                        {
                            aliasPool.Add(a);
                            curAliasCount++;
                        }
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
        List<WorkEntry> rawWorks,
        List<CharEntry> rawChars,
        List<string> aliasPoolList)
    {
        var works = rawWorks.ToArray();
        var chars = rawChars.ToArray();
        var aliasPool = aliasPoolList.ToArray();

        var workCharLists = new List<int>?[works.Length];
        var workPostings = new PostingBuilder(works.Length * 4);
        var charPostings = new PostingBuilder(chars.Length * 2);
        int totalWorkChars = 0;

        for (int i = 0; i < chars.Length; i++)
        {
            ref readonly var ch = ref chars[i];
            if ((uint)ch.WorkIndex < (uint)works.Length)
            {
                workCharLists[ch.WorkIndex] ??= new List<int>(8);
                workCharLists[ch.WorkIndex]!.Add(i);
                totalWorkChars++;
            }

            charPostings.Add(ch.Name, i);
            for (int ai = 0; ai < ch.AliasCount; ai++)
                charPostings.Add(aliasPool[ch.AliasStart + ai], i);
        }

        var workCharPool = totalWorkChars > 0 ? new int[totalWorkChars] : [];
        int poolOffset = 0;
        for (int i = 0; i < works.Length; i++)
        {
            var rw = works[i];
            if (workCharLists[i] is { Count: > 0 } cList)
            {
                cList.Sort((a, b) =>
                {
                    int popCmp = chars[b].Popularity.CompareTo(chars[a].Popularity);
                    return popCmp != 0 ? popCmp : string.CompareOrdinal(chars[a].Name, chars[b].Name);
                });
                int charStart = poolOffset;
                for (int k = 0; k < cList.Count; k++)
                    workCharPool[poolOffset++] = cList[k];
                works[i] = rw with { CharStart = charStart, CharCount = cList.Count };
            }

            workPostings.Add(rw.Name, i);
            for (int ai = 0; ai < rw.AliasCount; ai++)
                workPostings.Add(aliasPool[rw.AliasStart + ai], i);
        }

        return new CompiledLayer(
            works,
            chars,
            aliasPool,
            workCharPool,
            workPostings.Freeze(),
            charPostings.Freeze());
    }

    /// <summary>
    /// Builds a compact <see cref="PostingIndex"/> without allocating per-key <see cref="List{T}"/>
    /// or single-element <c>int[]</c> arrays for the ~95% of unique alias keys, and reuses the
    /// already-stored alias string instance whenever <see cref="TextKey.Normalize"/> is identity.
    /// </summary>
    private sealed class PostingBuilder
    {
        private readonly Dictionary<string, int> _map;
        private List<List<int>>? _multiLists;

        public PostingBuilder(int initialCapacity) =>
            _map = new Dictionary<string, int>(initialCapacity, StringComparer.Ordinal);

        public void Add(string? rawText, int index)
        {
            if (string.IsNullOrEmpty(rawText)) return;
            string key = TextKey.Normalize(rawText);
            if (key.Length == 0) return;
            // Reuse existing string object when normalization is identity (eliminates ~60% of duplicate key strings).
            if (string.Equals(key, rawText, StringComparison.Ordinal))
                key = rawText;

            if (!_map.TryGetValue(key, out int existing))
            {
                _map[key] = index;
                return;
            }

            if (existing >= 0)
            {
                if (existing == index) return;
                _multiLists ??= new List<List<int>>(64);
                int multiIdx = _multiLists.Count;
                _multiLists.Add(new List<int>(2) { existing, index });
                _map[key] = ~multiIdx;
                return;
            }

            var list = _multiLists![~existing];
            if (!list.Contains(index))
                list.Add(index);
        }

        public PostingIndex Freeze()
        {
            if (_map.Count == 0)
                return PostingIndex.Empty;

            int[][] multiHits;
            if (_multiLists is { Count: > 0 })
            {
                multiHits = new int[_multiLists.Count][];
                for (int i = 0; i < _multiLists.Count; i++)
                    multiHits[i] = _multiLists[i].ToArray();
            }
            else
            {
                multiHits = [];
            }

            return new PostingIndex(_map.ToFrozenDictionary(StringComparer.Ordinal), multiHits);
        }
    }

    private static string ResolveDefaultPackPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string candidate = Path.Combine(baseDir, DefaultAssetRelativePath);
        if (File.Exists(candidate)) return candidate;
        return Path.Combine(baseDir, "Assets", "WorkshopAliasPack.json.gz");
    }
}
