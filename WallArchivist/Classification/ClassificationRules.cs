using WallArchivist.Services;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallArchivist.Classification;

public sealed record NameRule(string Id, string Name, string[]? Aliases);
public sealed record CharacterRule(string Id, string Name, string[]? Aliases, bool RequiresWork = false,
    bool MatchWholeWords = false, bool? MatchTitle = null);
public sealed record WorkRule(string Id, string Name, string[]? Aliases, CharacterRule[]? Characters);
public sealed record CharacterReference(string WorkId, string CharacterId, string? Evidence = null);
public sealed record VisualEvidence(string Source, string? Clue);
public sealed record ItemVisualPatch(
    string[]? StyleScales = null,
    string[]? ColorTones = null,
    string? Brightness = null,
    string? Complexity = null,
    bool? Lock = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAnyDimension =>
        StyleScales is not null || ColorTones is not null || Brightness is not null || Complexity is not null;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEffectiveLock => Lock ?? true;

    internal void Validate(string itemId)
    {
        if (StyleScales is not null)
        {
            foreach (string id in StyleScales)
            {
                if (string.IsNullOrWhiteSpace(id) || !VisualStyleTaxonomy.TryGet(FacetKind.StyleScale, id, out _))
                    throw new InvalidDataException(UiText.Format($"项目 {itemId} 的视觉分类 styleScales 包含无效 ID：{id}"));
            }
        }
        if (ColorTones is not null)
        {
            foreach (string id in ColorTones)
            {
                if (string.IsNullOrWhiteSpace(id) || !VisualStyleTaxonomy.TryGet(FacetKind.ColorTone, id, out _))
                    throw new InvalidDataException(UiText.Format($"项目 {itemId} 的视觉分类 colorTones 包含无效 ID：{id}"));
            }
        }
        if (Brightness is not null
            && (string.IsNullOrWhiteSpace(Brightness) || !VisualStyleTaxonomy.TryGet(FacetKind.Brightness, Brightness, out _)))
        {
            throw new InvalidDataException(UiText.Format($"项目 {itemId} 的视觉分类 brightness 无效：{Brightness}"));
        }
        if (Complexity is not null
            && (string.IsNullOrWhiteSpace(Complexity) || !VisualStyleTaxonomy.TryGet(FacetKind.Complexity, Complexity, out _)))
        {
            throw new InvalidDataException(UiText.Format($"项目 {itemId} 的视觉分类 complexity 无效：{Complexity}"));
        }
    }

    internal ItemVisualPatch Normalize() => new(
        StyleScales?.Distinct(StringComparer.Ordinal).ToArray(),
        ColorTones?.Distinct(StringComparer.Ordinal).ToArray(),
        Brightness,
        Complexity,
        Lock);
}

public sealed record ItemLabels(
    string[]? WorkIds, CharacterReference[]? Characters, string[]? SceneryIds, string[]? CustomTags,
    VisualEvidence? Vision = null, Dictionary<string, string>? WorkEvidence = null,
    bool? ReplaceTitleWorksAndCharacters = null,
    ItemVisualPatch? Visual = null,
    string? Rating = null,
    string? RatingBasis = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasRatingOverride => Rating is not null || RatingBasis is not null;

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasSemanticContent =>
        (WorkIds is { Length: > 0 })
        || (Characters is { Length: > 0 })
        || (SceneryIds is { Length: > 0 })
        || (CustomTags is { Length: > 0 })
        || Vision is not null
        || (WorkEvidence is { Count: > 0 })
        || ReplaceTitleWorksAndCharacters == true;

    internal void ValidateRating(string itemId)
    {
        if (Rating is not null && !WallpaperContentRatings.TryParsePatchRating(Rating, out _))
            throw new InvalidDataException(UiText.Format($"项目 {itemId} 的分级 rating 无效：{Rating}（仅支持 safe / mild / nsfw / adult）"));
        if (RatingBasis is not null && !WallpaperContentRatings.TryParseRatingBasis(RatingBasis, out _))
            throw new InvalidDataException(UiText.Format($"项目 {itemId} 的分级依据 ratingBasis 无效：{RatingBasis}（仅支持 cover / full）"));
        if (Rating is null && RatingBasis is not null)
            throw new InvalidDataException(UiText.Format($"项目 {itemId} 指定了 ratingBasis 但缺少 rating 字段。"));
    }
}

public sealed partial record ClassificationRules(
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
        using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        }))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                RejectRemovedVisualFields(doc.RootElement);
        }
        var rules = JsonSerializer.Deserialize(json, ClassificationJsonContext.WebIndented.ClassificationRules);
        if (rules is null || rules.Version != CurrentVersion)
            throw new InvalidDataException(UiText.Get("规则文件的 version 必须为 1。"));
        rules.Validate();
        return rules;
    }

    internal static void RejectRemovedVisualFields(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        foreach (var section in root.EnumerateObject())
        {
            if (!string.Equals(section.Name, "items", StringComparison.OrdinalIgnoreCase)
                || section.Value.ValueKind != JsonValueKind.Object)
                continue;

            foreach (var item in section.Value.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var field in item.Value.EnumerateObject())
                {
                    if (!string.Equals(field.Name, "visual", StringComparison.OrdinalIgnoreCase)
                        || field.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    foreach (var visualProp in field.Value.EnumerateObject())
                    {
                        if (string.Equals(visualProp.Name, "mood", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(visualProp.Name, "moods", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException(
                                $"Item {item.Name} visual patch uses removed field '{visualProp.Name}'. Mood classification has been removed; use styleScales/colorTones/brightness/complexity.");
                        }
                    }
                }
            }
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, ClassificationJsonContext.WebIndented.ClassificationRules);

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
            labels.Visual?.Validate(id);
            labels.ValidateRating(id);
        }
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,79}\z")]
    private static partial Regex ValidRuleIdRegex();

    private static void ValidateRule(string id, string name, string[]? aliases)
    {
        if (id is null || !ValidRuleIdRegex().IsMatch(id))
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
