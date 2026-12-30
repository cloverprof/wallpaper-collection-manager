using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Single source of truth for the 14 canonical iconic <see cref="FacetKind.ObjectElement"/> categories.
/// Flat, concrete, visually verifiable nouns (zero subjective moods, zero promo UI badges).
/// </summary>
internal static class ObjectElementTaxonomy
{
    internal static readonly VisualCategoryDef[] Objects =
    [
        Def("sky", "天空/云海", ["天空", "云海", "蓝天", "星空", "极光", "月亮", "太阳", "云朵", "sky", "clouds", "starrysky", "aurora", "moon", "sun"]),
        Def("water", "水/海面", ["水", "海面", "海水", "海浪", "河流", "湖面", "水池", "倒影", "水洼", "water", "ocean", "sea", "waves", "river", "lake", "reflection", "puddle"]),
        Def("plant", "植物/花木", ["植物", "花木", "树木", "树叶", "草地", "盆栽", "花瓣", "藤蔓", "花朵", "樱花", "plant", "plants", "flora", "tree", "trees", "foliage", "leaves", "flower", "flowers", "petals", "vines"]),
        Def("vehicle-car", "车/跑车", ["车", "汽车", "跑车", "超跑", "轿车", "赛车", "机车", "摩托", "自行车", "car", "cars", "sportscar", "supercar", "jdm", "sedan", "vehicle", "motorcycle", "bike", "bicycle"]),
        Def("train-ship", "列车/舟船/飞行器", ["列车", "火车", "电车", "地铁", "船", "帆船", "游轮", "飞机", "飞船", "飞艇", "宇宙飞船", "train", "subway", "ship", "boat", "sailboat", "aircraft", "plane", "airplane", "airship", "spaceship"]),
        Def("animal-cat", "猫/动物", ["猫", "猫咪", "动物", "狗", "狐狸", "鸟", "鱼", "鲸鱼", "蝴蝶", "狼", "龙", "宠物", "cat", "cats", "animal", "animals", "dog", "fox", "bird", "fish", "whale", "butterfly", "wolf", "dragon", "pet"]),
        Def("building", "建筑/桥梁", ["建筑", "桥梁", "高楼", "摩天大楼", "塔", "城堡", "房屋", "大桥", "鸟居", "灯塔", "building", "buildings", "bridge", "tower", "castle", "house", "skyscraper", "torii", "lighthouse"]),
        Def("instrument", "乐器", ["乐器", "吉他", "钢琴", "小提琴", "架子鼓", "耳机", "麦克风", "合成器", "键盘", "instrument", "instruments", "guitar", "piano", "violin", "drums", "headphones", "microphone", "synth"]),
        Def("mecha-weapon", "机甲/武器", ["机甲", "武器", "机器人", "高达", "剑", "武士刀", "枪", "弓", "法杖", "盾牌", "刀", "mecha", "mech", "robot", "weapon", "weapons", "sword", "katana", "gun", "bow", "staff", "shield"]),
        Def("clock", "时钟/怀表", ["时钟", "怀表", "挂钟", "手表", "钟表", "齿轮钟", "clock", "watch", "pocketwatch", "wallclock", "timepiece"]),
        Def("umbrella", "雨伞", ["雨伞", "伞", "透明伞", "油纸伞", "阳伞", "和伞", "umbrella", "parasol", "wagasa"]),
        Def("lantern-neon", "灯饰/霓虹", ["灯饰", "霓虹", "霓虹灯", "灯笼", "路灯", "烛光", "蜡烛", "烟花", "招牌", "lantern", "lanterns", "neon", "neonsign", "streetlight", "candle", "fireworks"]),
        Def("wings-halo", "翅膀/光环", ["翅膀", "光环", "天使翅膀", "恶魔翅膀", "羽翼", "羽翅", "水晶", "wings", "wing", "halo", "angelwings", "crystal"]),
        Def("furniture-desk", "书桌/座椅/窗", ["书桌", "座椅", "窗", "窗户", "桌子", "椅子", "沙发", "书架", "台灯", "茶杯", "家具", "desk", "chair", "window", "table", "sofa", "couch", "bookshelf", "lamp", "teacup", "furniture"])
    ];

    private static readonly Dictionary<string, VisualCategoryDef> ById = BuildLookup();

    private static Dictionary<string, VisualCategoryDef> BuildLookup()
    {
        var map = new Dictionary<string, VisualCategoryDef>(Objects.Length, StringComparer.Ordinal);
        foreach (var def in Objects)
            map[def.Id] = def;
        return map;
    }

    private static VisualCategoryDef Def(string id, string name, string[] rawAliases)
    {
        var normalized = new HashSet<string>(StringComparer.Ordinal)
        {
            TextKey.Normalize(name),
            TextKey.Normalize(id)
        };
        foreach (string a in rawAliases)
        {
            string n = TextKey.Normalize(a);
            if (n.Length > 0) normalized.Add(n);
        }
        normalized.Remove("");
        return new VisualCategoryDef(FacetKind.ObjectElement, id, name, normalized.ToArray());
    }

    internal static bool TryGet(string? id, out VisualCategoryDef def)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            def = default!;
            return false;
        }
        return ById.TryGetValue(id, out def!);
    }

    internal static string CanonicalId(string? id) =>
        TryGet(id, out var def) ? def.Id : (id ?? "");

    internal static string DisplayName(string id) =>
        TryGet(id, out var def) ? UiText.Get(def.Name) : id;

    internal static bool MatchesQuery(string id, string rawValue, string normalizedValue)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;

        if (TryGet(id, out var def))
        {
            if (def.Name.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;
            if (normalizedValue.Length > 0)
            {
                string[] aliases = def.SearchAliases;
                for (int i = 0; i < aliases.Length; i++)
                {
                    if (aliases[i].Contains(normalizedValue, StringComparison.Ordinal))
                        return true;
                }
            }
            if (UiText.IsEnglish)
            {
                string localized = UiText.Get(def.Name);
                if (localized.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;
                if (normalizedValue.Length > 0
                    && TextKey.ContainsNormalized(localized, normalizedValue))
                    return true;
            }
        }
        return false;
    }
}
