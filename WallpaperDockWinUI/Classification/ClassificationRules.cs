using WallpaperDockWinUI.Services;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallpaperDockWinUI.Classification;

public sealed record NameRule(string Id, string Name, string[]? Aliases);
public sealed record CharacterRule(string Id, string Name, string[]? Aliases, bool RequiresWork = false,
    bool MatchWholeWords = false, bool? MatchTitle = null);
public sealed record WorkRule(string Id, string Name, string[]? Aliases, CharacterRule[]? Characters);
public sealed record CharacterReference(string WorkId, string CharacterId, string? Evidence = null);
public sealed record VisualEvidence(string Source, string? Clue);
public sealed record ItemLabels(
    string[]? WorkIds, CharacterReference[]? Characters, string[]? SceneryIds, string[]? CustomTags,
    VisualEvidence? Vision = null, Dictionary<string, string>? WorkEvidence = null,
    bool? ReplaceTitleWorksAndCharacters = null);

public sealed record ClassificationRules(
    int Version, WorkRule[]? Works, NameRule[]? Scenery, Dictionary<string, ItemLabels>? Items)
{
    public const int CurrentVersion = 1;
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static ClassificationRules Parse(string json)
    {
        var rules = JsonSerializer.Deserialize<ClassificationRules>(json, JsonOptions);
        if (rules is null || rules.Version != CurrentVersion)
            throw new InvalidDataException(UiText.Get("规则文件的 version 必须为 1。"));
        rules.Validate();
        return rules;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    private void Validate()
    {
        var works = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var scenery = new HashSet<string>(StringComparer.Ordinal);
        foreach (var work in Works ?? [])
        {
            if (work is null) throw new InvalidDataException(UiText.Get("作品规则不能为空。"));
            ValidateRule(work.Id, work.Name, work.Aliases);
            if (!works.TryAdd(work.Id, new(StringComparer.Ordinal))) Duplicate(work.Id);
            foreach (var character in work.Characters ?? [])
            {
                if (character is null) throw new InvalidDataException(UiText.Format($"作品 {work.Id} 有空的角色规则。"));
                ValidateRule(character.Id, character.Name, character.Aliases);
                if (!works[work.Id].Add(character.Id)) Duplicate($"{work.Id}/{character.Id}");
            }
        }

        foreach (var rule in Scenery ?? [])
        {
            if (rule is null) throw new InvalidDataException(UiText.Get("景色规则不能为空。"));
            ValidateRule(rule.Id, rule.Name, rule.Aliases);
            if (!scenery.Add(rule.Id)) Duplicate(rule.Id);
        }

        foreach (var (id, labels) in Items ?? [])
        {
            if (!ulong.TryParse(id, out var numericId) || numericId == 0 || numericId.ToString() != id || labels is null)
                throw new InvalidDataException(UiText.Format($"无效的创意工坊项目 ID：{id}"));
            foreach (var workId in labels.WorkIds ?? [])
                if (workId is null || !works.ContainsKey(workId)) Missing(id, workId);
            foreach (var (workId, evidence) in labels.WorkEvidence ?? [])
                if (labels.WorkIds?.Contains(workId, StringComparer.Ordinal) != true || !ValidText(evidence))
                    throw new InvalidDataException(UiText.Format($"项目 {id} 的作品依据无效：{workId}"));
            foreach (var reference in labels.Characters ?? [])
            {
                if (reference is null || reference.WorkId is null || reference.CharacterId is null
                    || !works.TryGetValue(reference.WorkId, out var characters) || !characters.Contains(reference.CharacterId))
                    throw new InvalidDataException(UiText.Format($"项目 {id} 引用了不存在的角色：{reference?.WorkId}/{reference?.CharacterId}"));
                if (reference.Evidence is not null && !ValidText(reference.Evidence))
                    throw new InvalidDataException(UiText.Format($"项目 {id} 的角色依据无效：{reference.CharacterId}"));
            }
            foreach (var sceneryId in labels.SceneryIds ?? [])
                if (sceneryId is null || !scenery.Contains(sceneryId)) Missing(id, sceneryId);
            foreach (var tag in labels.CustomTags ?? [])
                if (!ValidText(tag)) throw new InvalidDataException(UiText.Format($"项目 {id} 有无效的自定义标签。"));
            if (labels.Vision is { } vision
                && (!ValidText(vision.Source) || vision.Clue?.Length > 240))
                throw new InvalidDataException(UiText.Format($"项目 {id} 的视觉依据无效。"));
        }
    }

    private static void ValidateRule(string id, string name, string[]? aliases)
    {
        if (id is null || !Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9_-]{0,79}\z"))
            throw new InvalidDataException(UiText.Format($"无效的规则 ID：{id}。请用小写字母、数字、连字符或下划线。"));
        if (!ValidText(name) || (aliases ?? []).Any(alias => !ValidText(alias)))
            throw new InvalidDataException(UiText.Format($"规则 {id} 有空白或过长的名称或别名。"));
    }

    private static bool ValidText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 200 && TextKey.Normalize(text).Length > 0;

    private static void Duplicate(string id) => throw new InvalidDataException(UiText.Format($"规则 ID 重复：{id}"));
    private static void Missing(string itemId, string? ruleId) =>
        throw new InvalidDataException(UiText.Format($"项目 {itemId} 引用了不存在的规则：{ruleId}"));
}
