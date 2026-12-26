using System.IO;
using WallArchivist.Services;

namespace WallArchivist.Classification;

public sealed partial record ClassificationRules
{
    private static ClassificationRules ValidateInMemory(ClassificationRules rules)
    {
        if (rules.Version != CurrentVersion)
            throw new InvalidDataException(UiText.Get("规则文件的 version 必须为 1。"));
        rules.Validate();
        return rules;
    }

    public static bool CanEditCategory(FacetKey key) =>
        key.Id.Length > 0 && key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery
        && !key.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase)
        && !key.Id.Contains("/local:", StringComparison.OrdinalIgnoreCase);

    public ClassificationRules RenameCategory(FacetKey key, string newName, bool keepOldNameAsAlias)
    {
        if (!CanEditCategory(key))
            throw new InvalidOperationException(UiText.Get("此分类类型不支持重命名。"));

        string trimmed = (newName ?? "").Trim();
        if (!ValidText(trimmed))
            throw new InvalidDataException(UiText.Get("名称不能为空，且长度不能超过 200 个字符。"));

        var works = (Works ?? []).ToArray();
        var scenery = (Scenery ?? []).ToArray();

        switch (key.Kind)
        {
            case FacetKind.Work:
            {
                int index = Array.FindIndex(works, work => string.Equals(work.Id, key.Id, StringComparison.Ordinal));
                if (index < 0) throw new InvalidOperationException(UiText.Get("找不到对应的作品规则。"));
                if (works.Where((_, i) => i != index).Any(work => string.Equals(work.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(UiText.Get("已有同名作品，请使用“合并到其他分类…”。"));

                var current = works[index];
                var aliases = MergeAliases(current.Aliases,
                    keepOldNameAsAlias && !string.Equals(current.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                        ? [current.Name] : [],
                    trimmed);
                works[index] = current with { Name = trimmed, Aliases = aliases };
                return ValidateInMemory(this with { Works = works });
            }
            case FacetKind.Character:
            {
                var (workId, charId) = SplitCharacterKey(key.Id);
                int workIndex = Array.FindIndex(works, work => string.Equals(work.Id, workId, StringComparison.Ordinal));
                if (workIndex < 0) throw new InvalidOperationException(UiText.Get("找不到对应的作品规则。"));
                var characters = (works[workIndex].Characters ?? []).ToArray();
                int charIndex = Array.FindIndex(characters, ch => string.Equals(ch.Id, charId, StringComparison.Ordinal));
                if (charIndex < 0) throw new InvalidOperationException(UiText.Get("找不到对应的角色规则。"));
                if (characters.Where((_, i) => i != charIndex).Any(ch => string.Equals(ch.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(UiText.Get("当前作品下已有同名角色，请使用“合并到其他分类…”。"));

                var current = characters[charIndex];
                var aliases = MergeAliases(current.Aliases,
                    keepOldNameAsAlias && !string.Equals(current.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                        ? [current.Name] : [],
                    trimmed);
                characters[charIndex] = current with { Name = trimmed, Aliases = aliases };
                works[workIndex] = works[workIndex] with { Characters = characters };
                return ValidateInMemory(this with { Works = works });
            }
            case FacetKind.Scenery:
            {
                int index = Array.FindIndex(scenery, rule => string.Equals(rule.Id, key.Id, StringComparison.Ordinal));
                if (index < 0) throw new InvalidOperationException(UiText.Get("找不到对应的景色规则。"));
                if (scenery.Where((_, i) => i != index).Any(rule => string.Equals(rule.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(UiText.Get("已有同名景色分类，请使用“合并到其他分类…”。"));

                var current = scenery[index];
                var aliases = MergeAliases(current.Aliases,
                    keepOldNameAsAlias && !string.Equals(current.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                        ? [current.Name] : [],
                    trimmed);
                scenery[index] = current with { Name = trimmed, Aliases = aliases };
                return ValidateInMemory(this with { Scenery = scenery });
            }
            default:
                throw new InvalidOperationException(UiText.Get("此分类类型不支持重命名。"));
        }
    }

    public ClassificationRules MergeCategory(FacetKey source, FacetKey target, bool keepSourceNameAsAlias)
    {
        if (!CanEditCategory(source) || !CanEditCategory(target) || source.Kind != target.Kind || source == target)
            throw new InvalidOperationException(UiText.Get("只能合并同类型的不同分类。"));

        var works = (Works ?? []).ToList();
        var scenery = (Scenery ?? []).ToList();
        var items = Items is null
            ? null
            : new Dictionary<string, ItemLabels>(Items, StringComparer.Ordinal);

        switch (source.Kind)
        {
            case FacetKind.Character:
            {
                var (srcWorkId, srcCharId) = SplitCharacterKey(source.Id);
                var (dstWorkId, dstCharId) = SplitCharacterKey(target.Id);
                if (!string.Equals(srcWorkId, dstWorkId, StringComparison.Ordinal))
                    throw new InvalidOperationException(UiText.Get("只能在同一个作品下合并角色。"));

                int workIndex = works.FindIndex(work => string.Equals(work.Id, srcWorkId, StringComparison.Ordinal));
                if (workIndex < 0) throw new InvalidOperationException(UiText.Get("找不到对应的作品规则。"));
                var characters = (works[workIndex].Characters ?? []).ToList();
                int srcIndex = characters.FindIndex(ch => string.Equals(ch.Id, srcCharId, StringComparison.Ordinal));
                int dstIndex = characters.FindIndex(ch => string.Equals(ch.Id, dstCharId, StringComparison.Ordinal));
                if (srcIndex < 0 || dstIndex < 0) throw new InvalidOperationException(UiText.Get("找不到要合并的角色规则。"));

                var srcChar = characters[srcIndex];
                var dstChar = characters[dstIndex];
                var extra = keepSourceNameAsAlias ? (srcChar.Aliases ?? []).Prepend(srcChar.Name) : (srcChar.Aliases ?? []);
                characters[dstIndex] = dstChar with { Aliases = MergeAliases(dstChar.Aliases, extra, dstChar.Name) };
                characters.RemoveAt(srcIndex);
                works[workIndex] = works[workIndex] with { Characters = characters.ToArray() };

                if (items is not null)
                {
                    foreach (var itemId in items.Keys.ToArray())
                    {
                        var labels = items[itemId];
                        if (labels.Characters is not { Length: > 0 } refs) continue;
                        if (!refs.Any(r => r.WorkId == srcWorkId && r.CharacterId == srcCharId)) continue;
                        var rewritten = refs
                            .Select(r => r.WorkId == srcWorkId && r.CharacterId == srcCharId
                                ? r with { CharacterId = dstCharId } : r)
                            .GroupBy(r => (r.WorkId, r.CharacterId))
                            .Select(group => group.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Evidence)) ?? group.First())
                            .ToArray();
                        items[itemId] = labels with { Characters = rewritten };
                    }
                }
                return ValidateInMemory(this with { Works = works.ToArray(), Items = items });
            }
            case FacetKind.Work:
            {
                int srcIndex = works.FindIndex(work => string.Equals(work.Id, source.Id, StringComparison.Ordinal));
                int dstIndex = works.FindIndex(work => string.Equals(work.Id, target.Id, StringComparison.Ordinal));
                if (srcIndex < 0 || dstIndex < 0) throw new InvalidOperationException(UiText.Get("找不到要合并的作品规则。"));

                var srcWork = works[srcIndex];
                var dstWork = works[dstIndex];
                bool includeName = keepSourceNameAsAlias && !srcWork.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase);
                var extraWorkAliases = includeName ? (srcWork.Aliases ?? []).Prepend(srcWork.Name) : (srcWork.Aliases ?? []);
                var dstCharacters = (dstWork.Characters ?? []).ToList();
                var charMap = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var srcChar in srcWork.Characters ?? [])
                {
                    int existingIdx = dstCharacters.FindIndex(ch =>
                        string.Equals(ch.Id, srcChar.Id, StringComparison.Ordinal)
                        || string.Equals(TextKey.Normalize(ch.Name), TextKey.Normalize(srcChar.Name), StringComparison.Ordinal));
                    if (existingIdx >= 0)
                    {
                        var existing = dstCharacters[existingIdx];
                        dstCharacters[existingIdx] = existing with
                        {
                            Aliases = MergeAliases(existing.Aliases, (srcChar.Aliases ?? []).Prepend(srcChar.Name), existing.Name)
                        };
                        charMap[srcChar.Id] = existing.Id;
                    }
                    else
                    {
                        dstCharacters.Add(srcChar);
                        charMap[srcChar.Id] = srcChar.Id;
                    }
                }

                works[dstIndex] = dstWork with
                {
                    Aliases = MergeAliases(dstWork.Aliases, extraWorkAliases, dstWork.Name),
                    Characters = dstCharacters.ToArray()
                };
                works.RemoveAt(srcIndex);

                if (items is not null)
                {
                    foreach (var itemId in items.Keys.ToArray())
                    {
                        var labels = items[itemId];
                        bool touched = false;
                        string[]? workIds = labels.WorkIds;
                        if (workIds?.Contains(srcWork.Id, StringComparer.Ordinal) == true)
                        {
                            workIds = workIds.Select(id => id == srcWork.Id ? dstWork.Id : id)
                                .Distinct(StringComparer.Ordinal).ToArray();
                            touched = true;
                        }
                        Dictionary<string, string>? workEv = labels.WorkEvidence;
                        if (workEv?.ContainsKey(srcWork.Id) == true)
                        {
                            workEv = new Dictionary<string, string>(workEv, StringComparer.Ordinal);
                            string movedEvidence = workEv[srcWork.Id];
                            workEv.Remove(srcWork.Id);
                            workEv.TryAdd(dstWork.Id, movedEvidence);
                            touched = true;
                        }
                        CharacterReference[]? chars = labels.Characters;
                        if (chars?.Any(r => r.WorkId == srcWork.Id) == true)
                        {
                            chars = chars.Select(r => r.WorkId == srcWork.Id
                                    ? r with { WorkId = dstWork.Id, CharacterId = charMap.GetValueOrDefault(r.CharacterId, r.CharacterId) }
                                    : r)
                                .GroupBy(r => (r.WorkId, r.CharacterId))
                                .Select(group => group.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Evidence)) ?? group.First())
                                .ToArray();
                            touched = true;
                        }
                        if (touched)
                            items[itemId] = labels with { WorkIds = workIds, WorkEvidence = workEv, Characters = chars };
                    }
                }
                return ValidateInMemory(this with { Works = works.ToArray(), Items = items });
            }
            case FacetKind.Scenery:
            {
                int srcIndex = scenery.FindIndex(rule => string.Equals(rule.Id, source.Id, StringComparison.Ordinal));
                int dstIndex = scenery.FindIndex(rule => string.Equals(rule.Id, target.Id, StringComparison.Ordinal));
                if (srcIndex < 0 || dstIndex < 0) throw new InvalidOperationException(UiText.Get("找不到要合并的景色规则。"));

                var srcRule = scenery[srcIndex];
                var dstRule = scenery[dstIndex];
                var extra = keepSourceNameAsAlias ? (srcRule.Aliases ?? []).Prepend(srcRule.Name) : (srcRule.Aliases ?? []);
                scenery[dstIndex] = dstRule with { Aliases = MergeAliases(dstRule.Aliases, extra, dstRule.Name) };
                scenery.RemoveAt(srcIndex);

                if (items is not null)
                {
                    foreach (var itemId in items.Keys.ToArray())
                    {
                        var labels = items[itemId];
                        if (labels.SceneryIds?.Contains(srcRule.Id, StringComparer.Ordinal) != true) continue;
                        var rewritten = labels.SceneryIds.Select(id => id == srcRule.Id ? dstRule.Id : id)
                            .Distinct(StringComparer.Ordinal).ToArray();
                        items[itemId] = labels with { SceneryIds = rewritten };
                    }
                }
                return ValidateInMemory(this with { Scenery = scenery.ToArray(), Items = items });
            }
            default:
                throw new InvalidOperationException(UiText.Get("此分类类型不支持合并。"));
        }
    }

    private static (string WorkId, string CharId) SplitCharacterKey(string id)
    {
        int slash = id.IndexOf('/');
        if (slash <= 0 || slash == id.Length - 1)
            throw new InvalidDataException(UiText.Format($"无效的角色分类键：{id}"));
        return (id[..slash], id[(slash + 1)..]);
    }

    internal static string[]? MergeAliases(string[]? existing, IEnumerable<string> additions, string primaryName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primaryName.Trim() };
        var merged = new List<string>();
        foreach (string candidate in (existing ?? []).Concat(additions))
        {
            string trimmed = (candidate ?? "").Trim();
            if (ValidText(trimmed) && seen.Add(trimmed))
                merged.Add(trimmed);
        }
        return merged.Count > 0 ? merged.ToArray() : null;
    }
}
