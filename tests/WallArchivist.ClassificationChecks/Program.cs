using WallArchivist.Classification;
using WallArchivist.Services;

if (CommunityCli.TryHandle(args, out int communityExitCode))
{
    Environment.ExitCode = communityExitCode;
    return;
}

if (args is ["--benchmark-cover-v21"])
{
    WallArchivist.ClassificationChecks.BilibiliCoverV21Benchmark.Run();
    return;
}

if (args is ["--eval-similar", var evalJsonPath])
{
    SimilarWallpaperChecks.EvalOfflineDataset(evalJsonPath);
    return;
}

if (args is ["--bench-wpconfig", var benchWs, var benchWe])
{
    WallArchivist.ClassificationChecks.WallpaperConfigChecks.RunBenchmark(benchWs, benchWe);
    return;
}

if (args is ["--steam-favorites-read-only", var favoritesEngine])
{
    var favorites = await WorkshopSubscriptions.ReadFavoritesAsync(favoritesEngine, CancellationToken.None);
    Console.WriteLine($"Steam returned {favorites.Count:N0} Wallpaper Engine favorites.");
    return;
}

if (args is ["--steam-read-only", var engine])
{
    // UInt64.MaxValue is not a Steam Workshop ID. Preflight must skip it without sending a request.
    var result = await WorkshopSubscriptions.UnsubscribeAsync(engine, [ulong.MaxValue], null, CancellationToken.None);
    Check(result.AlreadyAbsent.SetEquals([ulong.MaxValue]) && result.Succeeded.Count == 0
        && result.Unconfirmed.Count == 0 && result.NotAttempted.Count == 0, "The live Steam client excludes an unrecognized ID");
    Console.WriteLine("Steam connection verified with no unsubscribe requests.");
    return;
}

if (args.Length > 0)
{
    var mode = args.Length >= 4 ? args[3] : null;
    if (args.Length is < 3 or > 5 || args[0] != "--library"
        || (mode is not null && mode is not ("--fetch-authors" or "--audit-file"))
        || (mode == "--audit-file" && args.Length != 5)
        || (mode == "--fetch-authors" && args.Length == 5 && args[4] != "--direct"))
        throw new ArgumentException("Usage: --library <workshop folder> <rule file> [--fetch-authors [--direct] | --audit-file <path>]");
    await InspectLibraryAsync(args[1], args[2], mode == "--fetch-authors",
        mode == "--fetch-authors" && args.Length == 5, mode == "--audit-file" ? args[4] : null);
    return;
}

const string sampleRules = """
{
  "version": 1,
  "works": [
    { "id": "waves", "name": "鸣潮", "aliases": ["Wuthering Waves", "WuWa"], "characters": [
      { "id": "phrolova", "name": "弗洛洛", "aliases": ["Phrolova", "フローヴァ"] },
      { "id": "shore", "name": "守岸人", "aliases": ["The Shorekeeper"] }
    ] },
    { "id": "genshin", "name": "原神", "characters": [
      { "id": "hu-tao", "name": "胡桃", "aliases": ["Hu Tao"], "requiresWork": true }
    ] }
  ],
  "scenery": [
    { "id": "rain", "name": "雨景", "aliases": ["Rain", "雨夜"] },
    { "id": "night", "name": "夜景", "aliases": ["雨夜", "Night Sky"] }
  ],
  "items": {
    "6": { "characters": [{ "workId": "waves", "characterId": "shore" }], "customTags": ["专注"],
           "vision": { "source": "原视频帧", "clue": "示例角色线索" } }
  }
}
""";
var rules = ClassificationRules.Parse(sampleRules);
var inputs = new[]
{
    Input("1", "Wuthering Waves / フローヴァ 雨夜", "Scene", "a"),
    Input("2", "鳴潮 - ＰＨＲＯＬＯＶＡ", "Video", "b"),
    Input("3", "4K Lo-Fi Train 胡桃", "Video", "a"),
    Input("4", "原神／Hu Tao Night Sky", "Scene", "b"),
    Input("5", "弗洛洛 · 壁纸", "Video", "a"),
    Input("6", "Untitled", "Web", "c"),
    Input("7", "Unnamed 4K Dynamic Wallpaper", "Scene", "a")
};
var index = new ClassificationIndex(inputs, rules);
var waves = new FacetKey(FacetKind.Work, "waves");
var phrolova = new FacetKey(FacetKind.Character, "waves/phrolova");
var scene = new FacetKey(FacetKind.Type, "scene");
var author = new FacetKey(FacetKind.Author, "a");
var rain = new FacetKey(FacetKind.Scenery, "rain");
var night = new FacetKey(FacetKind.Scenery, "night");
var genshin = new FacetKey(FacetKind.Work, "genshin");
var workUnknown = new FacetKey(FacetKind.Work, "");
var keys = inputs.Select(item => item.Key).ToArray();

Check(index.Matches("1", [waves, phrolova, author, scene, rain, night]), "All facets intersect");
Check(index.Matches("1", [rain, scene, author, phrolova, waves]), "Facet order does not affect results");
Check(!index.Matches("2", [waves, author, scene]), "Author and type constrain the result");
Check(index.Matches("2", [waves, phrolova]), "Traditional, full-width and Latin aliases collapse");
Check(!index.Matches("3", [rain]) && !index.Matches("3", [genshin]), "English boundaries and scoped role");
Check(index.Matches("4", [genshin, new(FacetKind.Character, "genshin/hu-tao"), night]), "Scoped role with explicit work");
Check(index.Matches("5", [waves, phrolova], TextKey.Normalize("WuWa")), "Unambiguous role infers the work and its search aliases");
Check(index.Matches("6", [waves, new(FacetKind.Character, "waves/shore"), new(FacetKind.Custom, "专注")]),
    "Imported role and custom tag");
Check(index.Matches("7", [workUnknown]), "Unknown works stay filterable");
var editable = index.EditableTags().ToDictionary(tag => tag.Key);
var huTao = new FacetKey(FacetKind.Character, "genshin/hu-tao");
Check(WallpaperTagOverrides.Matches(editable[huTao], "hu tao")
    && WallpaperTagOverrides.Matches(editable[phrolova], "フローヴァ"), "The tag picker matches multilingual aliases");
var handTag = new ClassificationTag(new(FacetKind.Custom, "壁纸校对"), "壁纸校对", "");
var originalTags = index.GetAutomaticTags("6").ToArray();
var editedTags = originalTags.Where(tag => tag.Key.Kind is not (FacetKind.Work or FacetKind.Character))
    .Concat([editable[genshin], editable[huTao], handTag]).ToArray();
var manualEdit = WallpaperTagOverrides.FromSelection(originalTags, null, editedTags);
var editedIndex = new ClassificationIndex(inputs, rules);
editedIndex.ApplyTagOverrides("6", manualEdit);
Check(editedIndex.Matches("6", [genshin, huTao, handTag.Key], "hu tao") && !editedIndex.Matches("6", [waves])
    && !editedIndex.Matches("6", [], "shorekeeper") && index.Matches("6", [waves])
    && editedIndex.Options(FacetKind.Work, ["6"], []).Single().Key == genshin
    && editedIndex.GetTags("6").Single(tag => tag.Key == huTao).Evidence == "手动添加",
    "Manual edits update the viewer, search and folders for just one wallpaper");
Check(WallpaperTagOverrides.FromSelection(editedTags, manualEdit, editedTags).Added.Any(tag => tag.Key == huTao),
    "Manual additions remain pinned when they also appear in automatic rules");
editedIndex.ApplyTagOverrides("6", new([], [waves]));
Check(editedIndex.Matches("6", [workUnknown])
    && !editedIndex.GetTags("6").Any(tag => tag.Key.Kind == FacetKind.Character),
    "Hiding a work also excludes any future automatic characters for that work");
editedIndex.ApplyTagOverrides("6", null);
Check(editedIndex.Matches("6", [waves]) && !editedIndex.Matches("6", [handTag.Key]), "Reset restores automatic tags");
var characters = index.Options(FacetKind.Character, keys.Where(key => index.Matches(key, [waves])), [waves]);
Check(characters.Count == 2 && characters.All(option => option.Key.Id.StartsWith("waves/")), "Work limits character suggestions");
Check(index.Options(FacetKind.Author, keys.Where(key => index.Matches(key, [phrolova])), [phrolova])
    .Single(option => option.Key == author).Count == 2, "Cascading author count");
Check(index.Options(FacetKind.TitleKeyword, keys, [], "train").Single().Count == 1, "Single-occurrence title keyword");
Check(!index.FrequentKeywords.Contains("4k"), "Resolution is excluded from automatic suggestions");
Check(ClassificationRules.Parse(rules.ToJson()).Items!.Count == 1, "Versioned JSON round-trip");
CheckRejected(sampleRules.Replace("\"characterId\": \"shore\"", "\"characterId\": \"missing\""),
    "Invalid imported roles are rejected");
CheckRejected(sampleRules.Replace("\"version\": 1", "\"version\": 2"), "Unknown versions are rejected");
Check(SteamWorkshopCatalog.ParseProfileName(
    "<profile><steamID64>42</steamID64><steamID><![CDATA[Example & test]]></steamID></profile>", "42")
    == "Example & test", "Steam profile name");
Check(SteamWorkshopCatalog.ParseProfileName("<profile><steamID64>41</steamID64><steamID>Wrong</steamID></profile>", "42") is null,
    "Mismatched Steam profile is rejected");
using var exported = new MemoryStream();
await ClassificationExchange.WriteAsync(exported,
    [Input("1", "Example title", "scene", "42") with { Key = "local-private-path", Preferences = ["private preference"] }],
    ["example"], rules);
exported.Position = 0;
using var exchange = await System.Text.Json.JsonDocument.ParseAsync(exported);
var exportedRow = exchange.RootElement.GetProperty("entries")[0];
Check(exportedRow.GetProperty("workshopId").GetString() == "1"
    && !exportedRow.TryGetProperty("key", out _)
    && !exportedRow.TryGetProperty("preferences", out _), "AI export omits private paths and preferences");
Check(ClassificationRules.Parse(exchange.RootElement.GetProperty("rules").GetRawText()).Items!.ContainsKey("6"),
    "Exported rule object can be imported");
Check(index.GetTags("6").Single(tag => tag.Key.Kind == FacetKind.Character).Evidence.Contains("原视频帧"),
    "Visual evidence reaches the assigned character");

var disambiguationRules = ClassificationRules.Parse("""
{
  "version": 1,
  "works": [
    { "id": "first", "name": "宇宙冒险", "characters": [
      { "id": "alice", "name": "爱丽丝", "aliases": ["Alice", "Captain Alice"] },
      { "id": "tiger", "name": "虎", "requiresWork": true, "matchWholeWords": true }
    ] },
    { "id": "second", "name": "深海探险", "characters": [
      { "id": "alice", "name": "爱丽丝", "aliases": ["Alice"] }
    ] }
  ],
  "items": {
    "5": { "workIds": ["second"], "workEvidence": { "second": "工坊简介" } },
    "6": { "characters": [{ "workId": "first", "characterId": "tiger", "evidence": "工坊署名" }],
           "vision": { "source": "原视频帧" } }
  }
}
""");
var disambiguation = new ClassificationIndex([
    Input("1", "爱丽丝 4K", "video", "a"),
    Input("2", "Captain Alice", "video", "a"),
    Input("3", "宇宙冒险 · 虎鲸", "video", "a"),
    Input("4", "宇宙冒险 · 虎 · 流星雨", "video", "a"),
    Input("5", "Alice", "video", "a"),
    Input("6", "Untitled", "video", "a")
], disambiguationRules);
var first = new FacetKey(FacetKind.Work, "first");
var second = new FacetKey(FacetKind.Work, "second");
var tiger = new FacetKey(FacetKind.Character, "first/tiger");
Check(disambiguation.Matches("1", [workUnknown]), "Shared character names need a work or a unique alias");
Check(disambiguation.Matches("2", [first]) && !disambiguation.Matches("2", [second]),
    "A longer unique name infers only its own work");
Check(!disambiguation.Matches("3", [tiger]) && disambiguation.Matches("4", [tiger]),
    "Whole-word rules match an isolated Han character only");
Check(disambiguation.Matches("5", [second, new(FacetKind.Character, "second/alice")])
    && !disambiguation.Matches("5", [first])
    && disambiguation.GetTags("5").Single(tag => tag.Key == second).Evidence == "工坊简介",
    "Work evidence scopes a shared role and remains visible");
Check(disambiguation.GetTags("6").Single(tag => tag.Key == first).Evidence.Contains("工坊署名")
    && disambiguation.GetTags("6").Single(tag => tag.Key == tiger).Evidence == "工坊署名",
    "Imported role evidence takes precedence and is attached to the inferred work");

var reviewedRules = ClassificationRules.Parse("""
{
  "version": 1,
  "works": [
    { "id": "first", "name": "宇宙冒险" },
    { "id": "second", "name": "深海探险", "characters": [
      { "id": "alice", "name": "爱丽丝", "matchTitle": false }
    ] }
  ],
  "scenery": [{ "id": "rain", "name": "雨景", "aliases": ["雨夜"] }],
  "items": {
    "1": { "replaceTitleWorksAndCharacters": true,
           "characters": [{ "workId": "second", "characterId": "alice", "evidence": "Reviewed" }] }
  }
}
""");
var reviewedRole = new FacetKey(FacetKind.Character, "second/alice");
var reviewedIndex = new ClassificationIndex([
    Input("1", "宇宙冒险 · 雨夜", "scene", "a"), Input("2", "深海探险 · 爱丽丝", "scene", "a")
], ClassificationRules.Parse(reviewedRules.ToJson()));
Check(reviewedIndex.Matches("1", [second, reviewedRole, rain, scene]) && !reviewedIndex.Matches("1", [first])
    && reviewedIndex.GetTags("1").Single(tag => tag.Key == reviewedRole).Evidence == "Reviewed",
    "A reviewed item can correct its work and character labels while keeping other facets");
Check(reviewedIndex.Matches("2", [second]) && !reviewedIndex.Matches("2", [reviewedRole]),
    "An imported character definition can be assigned only to reviewed wallpapers");

var directory = new ClassificationFolderPath();
var directoryInputs = new[]
{
    Input("21", "鸣潮 弗洛洛", "scene", "a"), Input("22", "鸣潮 守岸人", "scene", "a"),
    Input("23", "鸣潮", "video", "a"), Input("24", "鸣潮", "video", "b"), Input("25", "原神", "video", "a")
};
var directoryIndex = new ClassificationIndex(directoryInputs, rules);
var directoryKeys = directoryInputs.Select(item => item.Key).ToArray();
IReadOnlyList<FacetOption> Children(FacetKind kind)
{
    var scope = directory.Filters;
    return directoryIndex.Options(kind, directoryKeys.Where(key => directoryIndex.Matches(key, scope)), scope, limit: int.MaxValue);
}

Check(directory.Grouping == FacetKind.Work && directory.Depth == 0, "The directory starts at the work level");
var workFolder = Children(FacetKind.Work).Single(option => option.Key == waves);
Check(directory.TryOpen(workFolder) && directory.Grouping == FacetKind.Character,
    "A work opens the character level by default");
var partialRoleKeys = new[] { "21", "23", "24" };
var partialRoleWallpapers = partialRoleKeys.Select(key => new WallpaperInfo { ProjectJsonPath = key }).ToArray();
var partialRoles = new ClassificationFolderContents(directoryIndex.Options(FacetKind.Character, partialRoleKeys, [waves]));
bool IsInRoleFolder(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> folders) =>
    directoryIndex.MatchesAnyOption(wallpaper.ProjectJsonPath!, FacetKind.Character, folders);
var directRoleWallpapers = partialRoles.DirectWallpapers(partialRoleWallpapers, true, IsInRoleFolder).ToArray();
Check(directRoleWallpapers.Select(item => item.Wallpaper).SequenceEqual(partialRoleWallpapers)
    && directRoleWallpapers[0].SingleCategories?.Single().Key == phrolova
    && directRoleWallpapers.Skip(1).All(item => item.SingleCategories is null),
    "Entering a work shows wallpapers with no role alongside the singleton role card");
Check(partialRoles.DirectWallpapers(partialRoleWallpapers, false, IsInRoleFolder).Single().Wallpaper == partialRoleWallpapers[0],
    "Searching the current level displays only matching categories");
var bandKeys = new[] { new FacetKey(FacetKind.Character, "singer"), new(FacetKind.Character, "drummer"),
    new(FacetKind.Character, "keyboard") };
var bandOptions = bandKeys.Select(key => new FacetOption(key, key.Id, 2, "portrait-1")).ToArray();
var bandWallpapers = new[] { "portrait-1", "portrait-2", "music-video" }
    .Select(path => new WallpaperInfo { ProjectJsonPath = path }).ToArray();
bool IsInBandRole(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> roles) =>
    wallpaper.ProjectJsonPath != "music-video" && bandKeys.Any(roles.Contains);
var bandChildren = new ClassificationFolderContents(bandOptions, bandWallpapers, IsInBandRole);
Check(bandChildren.HasFlattenedFolders && bandChildren.Folders.Length == 0
    && bandChildren.DirectWallpapers(bandWallpapers, true, IsInBandRole).Select(entry => entry.Wallpaper)
        .SequenceEqual(bandWallpapers)
    && bandChildren.DirectWallpapers(bandWallpapers, false, IsInBandRole).Select(entry => entry.Wallpaper)
        .SequenceEqual(bandWallpapers.Take(2)),
    "Identical nested role folders show their wallpapers directly, including when matching a category search");
var alternate = new FacetKey(FacetKind.Character, "alternate");
bool IsInDifferentRole(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> roles) =>
    roles.Contains(alternate) && wallpaper.ProjectJsonPath != "portrait-1"
    || IsInBandRole(wallpaper, roles);
var overlappingRoles = new ClassificationFolderContents([bandOptions[0], new(alternate, "alternate", 2, "portrait-2")],
    bandWallpapers, IsInDifferentRole);
Check(overlappingRoles.Folders.Length == 2 && !overlappingRoles.HasFlattenedFolders,
    "Equal counts alone do not merge different nested folders");
Check(new ClassificationFolderContents(bandOptions, bandWallpapers[..2], IsInBandRole).Folders.Length == 0
    && new ClassificationFolderContents(bandOptions).Folders.Length == 3,
    "A common nested facet is flat while intentional top-level folders remain selectable");
directory.TrySetGrouping(FacetKind.Author);
var authorFolder = Children(FacetKind.Author).Single(option => option.Key == author);
Check(authorFolder.Count == 3 && directory.TryOpen(authorFolder), "Child author counts use only the opened work");
directory.TrySetGrouping(FacetKind.Type);
var typeFolder = Children(FacetKind.Type).Single(option => option.Key == scene);
var videoFolder = Children(FacetKind.Type).Single(option => option.Key.Id == "video");
var mixedTypes = new ClassificationFolderContents(Children(FacetKind.Type));
Check(mixedTypes.Folders.SequenceEqual([typeFolder]) && mixedTypes.Singles["23"].SequenceEqual([videoFolder])
    && !directory.TryOpen(videoFolder), "A singleton appears as its wallpaper in the parent and cannot be opened as a folder");
var looseWallpaper = new WallpaperInfo { ProjectJsonPath = "unmatched" };
var mixedWallpapers = new[] { "21", "22", "23" }.Select(key => new WallpaperInfo { ProjectJsonPath = key })
    .Append(looseWallpaper).ToArray();
bool IsInTypeFolder(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> folders) =>
    directoryIndex.MatchesAnyOption(wallpaper.ProjectJsonPath!, FacetKind.Type, folders);
Check(mixedTypes.DirectWallpapers(mixedWallpapers, true, IsInTypeFolder).Select(item => item.Wallpaper)
        .SequenceEqual([mixedWallpapers[2], looseWallpaper])
    && new ClassificationFolderContents([videoFolder]).DirectWallpapers(mixedWallpapers, true, IsInTypeFolder)
        .Select(item => item.Wallpaper).SequenceEqual(mixedWallpapers),
    "Members of a visible folder stay grouped and become direct wallpapers when that folder is hidden");
Check(typeFolder.Count == 2 && directory.TryOpen(typeFolder)
    && directory.Filters.SequenceEqual([waves, author, scene])
    && directoryKeys.Where(key => directoryIndex.Matches(key, directory.Filters)).SequenceEqual(["21", "22"]),
    "A work, author and type can form three levels of folders");
directory.GoTo(1);
Check(directory.Filters.SequenceEqual([waves]) && directory.Grouping == FacetKind.Author,
    "Going to an ancestor restores its grouping and clears its descendants");
directory.GoTo(0);
directory.TrySetGrouping(FacetKind.Author);
Check(directory.TryOpen(Children(FacetKind.Author).Single(option => option.Key == author)), "Any grouping can start a path");
directory.TrySetGrouping(FacetKind.Work);
Check(directory.TryOpen(Children(FacetKind.Work).Single(option => option.Key == waves))
    && directory.Grouping == FacetKind.Type && directory.TryOpen(Children(FacetKind.Type).Single(option => option.Key == scene))
    && directoryKeys.Where(key => directoryIndex.Matches(key, directory.Filters)).SequenceEqual(["21", "22"]),
    "Changing the level order keeps the same files in the terminal folder");
Check(!directory.TrySetGrouping(FacetKind.Author) && !directory.TryOpen(authorFolder),
    "An existing dimension and folder cannot repeat within a path");

var savedDuplicate = new ClassificationFolderPath();
savedDuplicate.RestoreGroupings(new Dictionary<int, FacetKind>
{
    [0] = FacetKind.Work, [1] = FacetKind.Work, [2] = FacetKind.Character
});
Check(savedDuplicate.TryOpen(workFolder) && savedDuplicate.Grouping == FacetKind.Character
    && !savedDuplicate.CanGroupBy(FacetKind.Work) && !savedDuplicate.TrySetGrouping(FacetKind.Work)
    && !savedDuplicate.TryOpen(new FacetOption(first, "另一个作品", 2)),
    "A stored duplicate dimension is ignored, including a different folder in the same dimension");
var roleFolder = new FacetOption(new FacetKey(FacetKind.Character, "waves/phrolova"), "弗洛洛", 2);
Check(savedDuplicate.TryOpen(roleFolder) && savedDuplicate.Grouping is null
    && !savedDuplicate.CanGroupBy(FacetKind.Work) && !savedDuplicate.CanGroupBy(FacetKind.Character)
    && savedDuplicate.CanGroupBy(FacetKind.Author),
    "Repeated saved levels stop cleanly while other dimensions remain available");
savedDuplicate.GoTo(0);
Check(savedDuplicate.Grouping == FacetKind.Work && savedDuplicate.CanGroupBy(FacetKind.Work)
    && savedDuplicate.TrySetGrouping(FacetKind.Author) && savedDuplicate.TryOpen(authorFolder)
    && savedDuplicate.Grouping == FacetKind.Work,
    "Going back releases dimensions and a saved level remains usable on a different path");

var crossover = new ClassificationIndex([Input("7", "宇宙冒险 · 深海探险 · Alice", "video", "a")], disambiguationRules);
Check(crossover.Options(FacetKind.Character, ["7"], []).Count == 2
    && crossover.Options(FacetKind.Character, ["7"], [first], "Alice").Single() is { Name: "爱丽丝" } localAlice
    && localAlice.Key.Id == "first/alice",
    "A work folder offers its own characters by name and supports their aliases");
var duplicateSingles = new ClassificationFolderContents(crossover.Options(FacetKind.Character, ["7", "7"], []));
Check(duplicateSingles.Folders.Length == 0 && duplicateSingles.Singles.Count == 1 && duplicateSingles.Singles["7"].Length == 2,
    "Multiple singleton labels share one card with both classification actions");
Check(new ClassificationFolderContents(directoryIndex.Options(FacetKind.Work, ["21"], [])).Singles.Count == 1
    && new ClassificationFolderContents(directoryIndex.Options(FacetKind.Work, ["21", "22"], [])).Folders.Single().Key == waves,
    "A group becomes a folder when its second wallpaper arrives");
Check(directoryIndex.Options(FacetKind.Work, ["22", "21", "22"], []).Single() is { Count: 2, CoverWallpaperKey: "22" }
    && directoryIndex.Options(FacetKind.Work, ["21", "22"], []).Single().CoverWallpaperKey == "21",
    "Equal-priority covers follow the current gallery order");
var everyone = new WallpaperInfo { WorkshopId = "21", PreviewPath = "everyone.jpg", ProjectRating = WallpaperContentRating.Everyone };
var questionable = new WallpaperInfo { WorkshopId = "22", PreviewPath = "teen.jpg", ProjectRating = WallpaperContentRating.Questionable };
var unknown = new WallpaperInfo { PreviewPath = "unknown.jpg" };
var mature = new WallpaperInfo { PreviewPath = "adult.jpg", ProjectRating = WallpaperContentRating.Everyone,
    WorkshopRating = WallpaperContentRatings.FromTags(["Anime", "Questionable", "Mature"]) };
var coverCandidates = new Dictionary<string, WallpaperInfo> { ["21"] = everyone, ["22"] = questionable };
int CoverPriority(FacetKey _, string key) => ClassificationFolderCover.PriorityOf(coverCandidates[key]);
Check(directoryIndex.Options(FacetKind.Work, ["22", "21"], [], coverPriority: CoverPriority).Single() is { Count: 2, CoverWallpaperKey: "21" }
    && new[] { everyone, questionable, unknown, mature, new WallpaperInfo() }
        .Select(wallpaper => ClassificationFolderCover.PriorityOf(wallpaper)).SequenceEqual([0, 1, 2, 4, int.MaxValue]),
    "Automatic covers use the lowest known rating and require a preview");
everyone.IsR18 = true;
Check(everyone.EffectiveRating == WallpaperContentRating.Mature && mature.EffectiveRating == WallpaperContentRating.Mature,
    "A manual R18 flag and the stricter cached rating both take precedence");
everyone.IsR18 = false;
var preferred = ClassificationFolderCover.IdentityOf(questionable);
int ManualCoverPriority(FacetKey _, string key) => ClassificationFolderCover.PriorityOf(coverCandidates[key], preferred);
Check(directoryIndex.Options(FacetKind.Work, ["21", "22"], [], coverPriority: ManualCoverPriority).Single().CoverWallpaperKey == "22"
    && directoryIndex.Options(FacetKind.Work, ["21"], [], coverPriority: ManualCoverPriority).Single().CoverWallpaperKey == "21",
    "A saved cover wins only within the current folder candidates");
var authorInputs = Enumerable.Range(10, 50).Select(id => Input(id.ToString(), "Untitled", "scene", $"author-{id}")).ToArray();
var authorIndex = new ClassificationIndex(authorInputs, disambiguationRules);
Check(authorIndex.Options(FacetKind.Author, authorInputs.Select(item => item.Key), [], limit: int.MaxValue).Count == 50,
    "Folder browsing can list authors beyond the previous suggestion limit");
var tempProfile = Directory.CreateTempSubdirectory("wallarchivist-classification-");
const string profileVariable = LocalDataPaths.ProfileVariable;
string? originalProfile = Environment.GetEnvironmentVariable(profileVariable);
var fixturePath = Path.Combine(tempProfile.FullName, "project.json");
string activeProfile = LocalDataPaths.LegacyActiveProfilePath(tempProfile.FullName);
string installedData = Path.Combine(tempProfile.FullName, "InstalledProfile");
string recoveryDirectory = Path.Combine(tempProfile.FullName, "Recovery");
try
{
    AppearanceChecks.Run(tempProfile.FullName, Check);
    string installProfile = Path.Combine(tempProfile.FullName, LocalDataPaths.InstallationProfileFile);
    string legacyInstallProfile = Path.Combine(tempProfile.FullName, LocalDataPaths.LegacyInstallationProfileFile);
    string registeredData = Path.Combine(tempProfile.FullName, "RegisteredProfile");
    string environmentData = Path.Combine(tempProfile.FullName, "EnvironmentProfile");
    string launchData = Path.Combine(tempProfile.FullName, "Launch Profile");
    Check(LocalDataPaths.ResolveProfileDirectory([], null, tempProfile.FullName, tempProfile.FullName)
        == Path.Combine(tempProfile.FullName, AppIdentity.Name),
        "An unconfigured installation uses the standard profile");
    File.WriteAllText(legacyInstallProfile, "LegacyProfile");
    Check(LocalDataPaths.ResolveProfileDirectory([], null, tempProfile.FullName, tempProfile.FullName)
        == Path.Combine(tempProfile.FullName, "LegacyProfile"), "An existing installation keeps its profile");
    File.WriteAllText(installProfile, "InstalledProfile");
    Check(LocalDataPaths.ResolveProfileDirectory(["--windowed"], null, tempProfile.FullName, tempProfile.FullName)
        == installedData, "A launch without a user profile and override uses the installed profile");
    Directory.CreateDirectory(Path.GetDirectoryName(activeProfile)!);
    File.WriteAllText(activeProfile, "RegisteredProfile");
    Check(LocalDataPaths.ResolveProfileDirectory(["--windowed"], null, tempProfile.FullName, tempProfile.FullName)
            == installedData
        && LocalDataPaths.ResolveProfileDirectory([], null, launchData, tempProfile.FullName) == registeredData,
        "An explicitly configured installation takes priority over the older user profile pointer");
    Check(LocalDataPaths.ResolveProfileDirectory([], environmentData, tempProfile.FullName, tempProfile.FullName)
        == environmentData, "An intentional environment override selects an isolated profile");
    Check(LocalDataPaths.ResolveProfileDirectory(["--windowed", "--profile", launchData], environmentData,
        tempProfile.FullName, tempProfile.FullName) == launchData,
        "The shortcut profile is resolved directly for all services");

    File.WriteAllText(Path.Combine(tempProfile.FullName, LocalDataPaths.InstallationRecoveryFile), recoveryDirectory);
    Check(LocalDataPaths.ResolveClassificationRecoveryDirectory(installedData, tempProfile.FullName, tempProfile.FullName)
            == recoveryDirectory
        && LocalDataPaths.ResolveClassificationRecoveryDirectory(launchData, tempProfile.FullName, tempProfile.FullName) is null,
        "An isolated launch cannot read or write the installed library's recovery copy");

    string defaults = Path.Combine(tempProfile.FullName, "default-rules.json");
    string primary = Path.Combine(tempProfile.FullName, "classification.rules.json");
    File.WriteAllText(defaults, """{"version":1,"works":[],"scenery":[]}""");
    var ruleStore = new ClassificationStore(tempProfile.FullName, defaults);
    Check(ruleStore.ReadTagOverrides().Count == 0, "Profiles from earlier versions have no manual overrides");
    ruleStore.SaveTagOverrides(new() { ["workshop:6"] = manualEdit });
    var reloadedTags = ruleStore.ReadTagOverrides()["workshop:6"];
    Check(reloadedTags.Removed.Contains(waves) && reloadedTags.Added.Any(tag => tag.Key == handTag.Key),
        "Removed and added tags survive reopening the profile");
    ruleStore.SaveTagOverrides([]);
    string manualFile = Path.Combine(tempProfile.FullName, "classification.manual.json");
    File.WriteAllText(manualFile, "{");
    Check(ruleStore.ReadTagOverrides()["workshop:6"].Removed.Contains(waves), "Manual tag settings recover from their previous save");
    CheckNativePlaylists(tempProfile);
    WallpaperSetChecks.Run(tempProfile.FullName, Check);
    Check(ruleStore.ReadRules() is { Rules.Works.Length: 0, Notice: not null },
        "The starter rules are identified when no local rules exist");
    File.WriteAllText(primary, sampleRules);
    var loadedRules = ruleStore.ReadRules();
    Check(loadedRules.Notice is null && loadedRules.Rules.Works is { Length: > 0 },
        "The primary personal rules are loaded when present");
    Check(File.ReadAllText(primary + ".last-good") == sampleRules,
        "Loading a valid file captures externally saved rules for recovery");
    File.Copy(defaults, primary + ".previous");
    File.WriteAllText(primary, "{");
    Check(ruleStore.ReadRules() is { Rules.Works.Length: > 0, Notice: not null },
        "A bad primary file recovers the latest valid personal rules ahead of the older backup");
    File.Delete(primary);
    Check(ruleStore.ReadRules() is { Rules.Works.Length: > 0, Notice: not null, IsLocal: true } recovered
        && recovered.Revision == loadedRules.Revision,
        "A missing primary file can recover the latest valid personal rules");
    var savedRules = loadedRules.Rules with
    {
        Works = [loadedRules.Rules.Works![0] with { Name = "新保存的作品" }, ..loadedRules.Rules.Works.Skip(1)]
    };
    string savedRevision = ruleStore.SaveRules(savedRules);
    File.Delete(primary);
    var recoveredSave = ruleStore.ReadRules();
    Check(recoveredSave.Rules.Works![0].Name == "新保存的作品"
        && recoveredSave.Revision == savedRevision && savedRevision != loadedRules.Revision,
        "Saving updates the recovery copy before the next process opens the profile");
    File.WriteAllText(primary + ".last-good", "{");
    File.WriteAllText(primary + ".previous", sampleRules);
    Check(ruleStore.ReadRules().Rules.Works![0].Name == loadedRules.Rules.Works[0].Name,
        "The loader can still use the previous-save backup if the recovery copy is unreadable");

    var installedStore = new ClassificationStore(installedData, defaults, recoveryDirectory);
    string installedPrimary = Path.Combine(installedData, "classification.rules.json");
    Directory.CreateDirectory(installedData);
    File.WriteAllText(installedPrimary, sampleRules);
    _ = installedStore.ReadRules();
    Check(File.ReadAllText(Path.Combine(recoveryDirectory, "classification.rules.json")) == sampleRules,
        "A valid on-disk edit is copied to the independent recovery folder");
    string installedRevision = installedStore.SaveRules(savedRules);
    File.Delete(installedPrimary);
    File.Delete(installedPrimary + ".last-good");
    File.Delete(installedPrimary + ".previous");
    Check(new ClassificationStore(installedData, defaults, recoveryDirectory).ReadRules()
        is { IsLocal: true, Notice: not null } installedRecovery && installedRecovery.Revision == installedRevision,
        "A cold start recovers the latest rules when the entire profile has no rule files");

    var folderStore = new ClassificationStore(tempProfile.FullName, "unused.json");
    var hidden = new HiddenClassificationFolder(waves, "鸣潮");
    File.WriteAllText(Path.Combine(tempProfile.FullName, "classification.directory.json"), """{"groupings":{},"hiddenFolders":[]}""");
    Check(folderStore.ReadDirectorySettings() is { Covers.Length: 0, SceneryShortcut: null },
        "Older profiles load with automatic covers and no scenery shortcut");
    var settings = new ClassificationDirectorySettings(new() { [0] = FacetKind.Author, [2] = FacetKind.Type }, [hidden], []);
    folderStore.SaveDirectorySettings(settings.WithCover([waves], "workshop:22").WithCover([author, waves], "workshop:21"));
    var saved = folderStore.ReadDirectorySettings();
    var reopened = new ClassificationFolderPath();
    reopened.RestoreGroupings(saved.Groupings);
    Check(saved.HiddenFolders.SequenceEqual([hidden]) && reopened.Grouping == FacetKind.Author && saved.Groupings[2] == FacetKind.Type,
        "Hidden classifications and custom layer order are restored when the profile reopens");
    Check(saved.CoverFor([waves]) == "workshop:22" && saved.CoverFor([author, waves]) == "workshop:21"
        && saved.Covers.Count(cover => cover.IsChildOf([author])) == 1
        && saved.WithCover([waves], null).CoverFor([author, waves]) == "workshop:21"
        && saved.WithCover([waves], null).CoverFor([waves]) is null,
        "Restoring an automatic cover leaves separately scoped choices intact");
    folderStore.SaveDirectorySettings(saved with { HiddenFolders = [] });
    Check(folderStore.ReadDirectorySettings() is { HiddenFolders.Length: 0, Groupings.Count: 2 },
        "Restoring a hidden folder preserves the layer order");

    var legacyView = new SavedGalleryView("Legacy", [], [], 1, false, "", "", true, false, []);
    var mixedRatings = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Mature;
    var sceneryShortcut = new SceneryShortcut(120, Control: true);
    folderStore.SaveDirectorySettings(saved with
    {
        SceneryShortcut = sceneryShortcut,
        SavedViews = [legacyView, legacyView with { Name = "Mixed ratings", AgeRatings = mixedRatings, RatingFilterVersion = WallpaperContentRatings.CurrentFilterVersion }]
    });
    var ratingSettings = folderStore.ReadDirectorySettings();
    Check(ratingSettings.SceneryShortcut == sceneryShortcut
        && SceneryShortcut.Normalize(new(115, Alt: true)) is null,
        "The optional shortcut round-trips without accepting a system shortcut");
    Check(ratingSettings.SavedViews[0].GetAgeRatings().Allows(WallpaperContentRating.Unknown)
        && !ratingSettings.SavedViews[0].GetAgeRatings().Allows(WallpaperContentRating.Mature)
        && ratingSettings.SavedViews[1].GetAgeRatings() == mixedRatings
        && !mixedRatings.Allows(WallpaperContentRating.Questionable),
        "Legacy modes keep their behavior and saved views preserve a multi-rating selection");

    Environment.SetEnvironmentVariable(profileVariable, tempProfile.FullName);
    File.WriteAllText(fixturePath, "{}");
    var favorites = new FavoritesService();
    favorites.AddGroup("Remove");
    favorites.AddGroup("Keep");
    favorites.AddGroupToWallpaper(fixturePath, "Remove");
    favorites.AddGroupToWallpaper(fixturePath, "Keep");
    favorites.SetAlias(fixturePath, "Kept title");
    var offlinePath = Path.Combine(tempProfile.FullName, "unavailable-project.json");
    favorites.AddGroupToWallpaper(offlinePath, "Remove");
    favorites.RemoveGroup("Remove");
    Check(favorites.GetAllGroups().SequenceEqual(["Keep"]) && favorites.GetGroups(fixturePath)?.SequenceEqual(["Keep"]) == true
        && favorites.GetGroups(offlinePath) is null && favorites.GetAlias(fixturePath) == "Kept title" && File.Exists(fixturePath),
        "Deleting a manual group clears saved assignments only, including unavailable items");
    WallpaperNamingChecks.Run(tempProfile.FullName, favorites, fixturePath, Check);

    var workshopFixture = tempProfile.CreateSubdirectory("123");
    var workshopProject = Path.Combine(workshopFixture.FullName, "project.json");
    try
    {
        var scanner = new WallpaperEngineService(new SteamLibraryService());
        File.WriteAllText(workshopProject, """{"title":"Test","contentrating":"Questionable"}""");
        var scanned = scanner.ScanWallpapers(tempProfile.FullName).Single();
        File.WriteAllText(workshopProject, """{"title":"Legacy","contentrating":15}""");
        Check(scanned.ProjectRating == WallpaperContentRating.Questionable
            && scanner.ScanWallpapers(tempProfile.FullName).Single().ProjectRating == WallpaperContentRating.Unknown,
            "The project reader loads the Workshop content rating and tolerates legacy values");
    }
    finally
    {
        File.Delete(workshopProject);
        workshopFixture.Delete();
    }
}
finally
{
    Environment.SetEnvironmentVariable(profileVariable, originalProfile);
    foreach (var name in new[] { "classification.directory.json", "groups.json", "groups.json.previous", "metadata.json", "metadata.json.previous", "project.json",
        LocalDataPaths.InstallationProfileFile, LocalDataPaths.LegacyInstallationProfileFile, "default-rules.json",
        LocalDataPaths.InstallationRecoveryFile,
        "classification.rules.json", "classification.rules.json.previous", "classification.rules.json.last-good",
        "classification.manual.json", "classification.manual.json.previous",
        WallpaperSetStore.FileName, WallpaperSetStore.FileName + ".previous" })
        File.Delete(Path.Combine(tempProfile.FullName, name));
    foreach (string testDirectory in new[] { installedData, recoveryDirectory }.Where(Directory.Exists))
    {
        foreach (string suffix in new[] { "", ".last-good", ".previous" })
            File.Delete(Path.Combine(testDirectory, "classification.rules.json" + suffix));
        Directory.Delete(testDirectory);
    }
    File.Delete(activeProfile);
    string settingsFolder = Path.GetDirectoryName(activeProfile)!;
    if (Directory.Exists(settingsFolder)) Directory.Delete(settingsFolder);
    tempProfile.Delete();
}
ClassificationReviewChecks.Run();
AiClassificationWorkflowChecks.Run(Check);
ClassificationHistoryChecks.Run(Check);
WorkshopDiscoveryChecks.Run(Check);
WallArchivist.ClassificationChecks.WorkshopBackendChecks.Run(Check);
WorkshopDiagnosticsChecks.Run(Check);
WorkshopControllerChecks.Run(Check);
ScreenshotImportChecks.Run(Check);
BilibiliHarvestChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliHarvestV2Checks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliCandidateRankerChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliCompareUiChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliWorkbenchV2Checks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliCoverMatcherChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliCoverV2WireChecks.Run(Check);
WallpaperSharePackChecks.Run(Check);
GallerySortingChecks.Run(Check);
CommunityClassificationChecks.Run(Check);
CharacterGroupingChecks.Run(Check);
ChaosHardeningChecks.Run(Check);
SecurityAuditChecks.Run(Check);
SimilarWallpaperChecks.Run(Check);
WallArchivist.ClassificationChecks.FeatureLogicChecks.Run(Check);
WallArchivist.ClassificationChecks.WallpaperConfigChecks.Run(Check);
WallArchivist.ClassificationChecks.WallpaperConfigV2Checks.Run(Check);
WallArchivist.ClassificationChecks.WallpaperThemeCacheChecks.Run(Check);
WallArchivist.ClassificationChecks.ThemePresetChecks.Run(Check);
WallArchivist.ClassificationChecks.StartupThemeFollowChecks.Run(Check);
WallArchivist.ClassificationChecks.ThemeCropperChecks.Run(Check);
WallArchivist.ClassificationChecks.RailTransparencyChecks.Run(Path.GetTempPath(), Check);
WallArchivist.ClassificationChecks.TextReadabilityChecks.Run(Check);
WallArchivist.ClassificationChecks.HeaderCollapseChecks.Run(Check);
WallArchivist.ClassificationChecks.UxClarityChecks.Run(Check);
WallArchivist.ClassificationChecks.LocalVisionChecks.Run(Check);
WallArchivist.ClassificationChecks.VisualMoodChecks.Run(Check);
WallArchivist.ClassificationChecks.AiVisualPatchChecks.Run(Check);
WallArchivist.ClassificationChecks.UiSoundChecks.Run(Check);
WallArchivist.ClassificationChecks.RandomPickDeckChecks.Run(Check);
WallArchivist.ClassificationChecks.UsageStatsAndVaultChecks.Run(Check);
WallArchivist.ClassificationChecks.InstallerUpdaterChecks.Run(Check);
WallArchivist.ClassificationChecks.CoverCrossfadeChecks.Run(Check);
WallArchivist.ClassificationChecks.WindowMaterialStateChecks.Run(Check);
WallArchivist.ClassificationChecks.HdExportChecks.Run(Check);
WallArchivist.ClassificationChecks.SessionStateChecks.Run(Check);
WallArchivist.ClassificationChecks.TourStateMachineChecks.Run(Check);
WallArchivist.ClassificationChecks.WallpaperFxChecks.Run(Check);
WallArchivist.ClassificationChecks.DockAndStudioSidebarChecks.Run(Check);
WallArchivist.ClassificationChecks.ImageCacheShutdownChecks.Run(Check);
WallArchivist.ClassificationChecks.NativeImageStreamGuardChecks.Run(Check);
WallArchivist.ClassificationChecks.MenuFlyoutGuardChecks.Run(Check);
WallArchivist.ClassificationChecks.SearchChipsAndCommunityVersionChecks.Run(Check);
WallArchivist.ClassificationChecks.WindowPresetsChecks.Run(Check);
WallArchivist.ClassificationChecks.BatchToolbarAndLinkageChecks.Run(Check);
WallArchivist.ClassificationChecks.StatusBarUndoChecks.Run(Check);
WallArchivist.ClassificationChecks.TopicWorkToggleChecks.Run(Check);
WallArchivist.ClassificationChecks.ArchiveRatingChecks.Run(Check);
WallArchivist.ClassificationChecks.TagOrganizerChecks.Run(Check);
WallArchivist.ClassificationChecks.PreReleaseVaultShareChecks.Run(Check);
WallArchivist.ClassificationChecks.ScopedPinChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliV3CoreChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliWave1OverhaulChecks.Run(Check);
WallArchivist.ClassificationChecks.BilibiliWave2OverhaulChecks.Run(Check);
CheckEnglishTranslations();
CheckGuideExamples();
Console.WriteLine("Classification checks passed.");

static void CheckGuideExamples()
{
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root != null && !File.Exists(Path.Combine(root.FullName, "docs", "AI-Classification.md")))
        root = root.Parent;
    Check(root is not null, "Locate shipped guide examples");
    foreach (var file in new[] { "AI-Classification.md", "library-classification.md" })
    {
        string guide = File.ReadAllText(Path.Combine(root!.FullName, "docs", file));
        var blocks = System.Text.RegularExpressions.Regex.Matches(guide, @"(?ms)^```json\s*\r?\n(.+?)^```");
        Check(blocks.Count > 0, $"Guide includes a JSON example: {file}");
        foreach (System.Text.RegularExpressions.Match block in blocks)
        {
            var example = block.Groups[1].Value;
            using var doc = System.Text.Json.JsonDocument.Parse(example);
            if (doc.RootElement.TryGetProperty("analyzedItems", out var analyzedItems)
                && doc.RootElement.TryGetProperty("version", out var verEl)
                && verEl.GetInt32() == BilibiliHarvestCheckpointStore.CurrentVersion)
            {
                Check(analyzedItems.ValueKind == System.Text.Json.JsonValueKind.Array && analyzedItems.GetArrayLength() >= 2,
                    $"Guide checkpoint protocol JSON parses cleanly: {file}");
                continue;
            }
            var expected = ClassificationRules.Parse(example);
            var personal = new ClassificationRules(1, [], [], []);
            var (merged, summary) = CommunityClassification.MergePatchIntoPersonal(personal, null, example);
            Check(summary.HasChanges && merged.Items?.Count == expected.Items?.Count
                && merged.Works?.Length == expected.Works?.Length && merged.Scenery?.Length == expected.Scenery?.Length,
                $"Guide JSON imports as a personal patch: {file}");
        }
    }
}

static void CheckEnglishTranslations()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
        dir = dir.Parent;
    Check(dir is not null, "Locate repository root for UiText.json localization check");

    string appDir = Path.Combine(dir!.FullName, "WallArchivist");
    string jsonPath = Path.Combine(appDir, "Assets", "UiText.json");
    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
    var english = doc.RootElement.GetProperty("English").EnumerateObject()
        .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
    var missing = new SortedSet<string>(StringComparer.Ordinal);

    foreach (var resource in doc.RootElement.GetProperty("Resources").EnumerateObject())
    {
        string value = resource.Value.GetString() ?? "";
        if (!english.TryGetValue(value, out var translated) || string.IsNullOrWhiteSpace(translated))
            missing.Add($"Resource:{resource.Name} => {value}");
    }

    var getPattern = new System.Text.RegularExpressions.Regex(@"UiText\.Get\(\s*""((?:\\.|[^""\\])*)""\s*\)");
    var fmtPattern = new System.Text.RegularExpressions.Regex(@"UiText\.Format\(\s*\$""((?:\\.|[^""\\])*)""\s*\)");
    var holePattern = new System.Text.RegularExpressions.Regex(@"\{([^{}:]+)(:[^{}]+)?\}");

    foreach (string csFile in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
    {
        if (csFile.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
            || csFile.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
            continue;
        string code = File.ReadAllText(csFile);
        foreach (System.Text.RegularExpressions.Match match in getPattern.Matches(code))
        {
            string key = System.Text.RegularExpressions.Regex.Unescape(match.Groups[1].Value);
            if (!english.TryGetValue(key, out var translated) || string.IsNullOrWhiteSpace(translated))
                missing.Add($"Get:{Path.GetFileName(csFile)} => {key}");
        }
        foreach (System.Text.RegularExpressions.Match match in fmtPattern.Matches(code))
        {
            int idx = 0;
            string template = holePattern.Replace(match.Groups[1].Value, hole => $"{{{idx++}{hole.Groups[2].Value}}}");
            string key = System.Text.RegularExpressions.Regex.Unescape(template);
            if (!english.TryGetValue(key, out var translated) || string.IsNullOrWhiteSpace(translated))
                missing.Add($"Format:{Path.GetFileName(csFile)} => {key}");
        }
    }

    Check(missing.Count == 0, $"All UI strings have English translations in UiText.json (missing: {string.Join(" | ", missing.Take(5))})");

    var xamlAndCs = Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
        .Where(f => (f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            && !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
            && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
        .Select(File.ReadAllText)
        .ToArray();
    var orphanResources = doc.RootElement.GetProperty("Resources").EnumerateObject()
        .Select(r => r.Name)
        .Where(name => !xamlAndCs.Any(text => text.Contains(name, StringComparison.Ordinal)))
        .ToArray();
    Check(orphanResources.Length == 0,
        $"No orphan Resource keys in UiText.json (found: {string.Join(", ", orphanResources.Take(5))})");
}

static void CheckNativePlaylists(DirectoryInfo tempProfile)
{
    var testDirectory = tempProfile.CreateSubdirectory("engine fixture");
    string executable = Path.Combine(testDirectory.FullName, "wallpaper64.exe");
    string configPath = Path.Combine(testDirectory.FullName, "config.json");
    string project = Path.Combine(testDirectory.FullName, "project.json");
    string package = Path.Combine(testDirectory.FullName, "scene.pkg");
    var browser = new System.Text.Json.Nodes.JsonObject { ["view"] = "grid" };
    var config = new System.Text.Json.Nodes.JsonObject
    {
        [Environment.UserName] = new System.Text.Json.Nodes.JsonObject
        {
            ["general"] = new System.Text.Json.Nodes.JsonObject { ["browser"] = browser }
        }
    };
    try
    {
        File.WriteAllBytes(executable, []);
        File.WriteAllBytes(package, []);
        File.WriteAllText(configPath, config.ToJsonString());
        File.WriteAllText(project, """{"type":"scene","file":"scene.json"}""");
        var service = new WallpaperEnginePlaylists(executable);
        Check(!service.DesktopWallpaper().Enabled, "Engine desktop image is off when the preference is absent");
        var general = config[Environment.UserName]!["general"]!;
        general["user"] = System.Text.Json.Nodes.JsonNode.Parse("""{"overridewallpaper":false,"overridelockscreen":false,"unknown":123}""");
        general["wallpaperconfig"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"selectedwallpapers":{"Monitor1":{"file":"secondary"},"Monitor0":{"file":"primary"}}}
            """);
        config["other-user"] = System.Text.Json.Nodes.JsonNode.Parse("""{"general":{"user":{"overridewallpaper":false}}}""");
        File.WriteAllText(configPath, config.ToJsonString());
        EngineDesktopSetup.EnableAsync(service).GetAwaiter().GetResult();
        Check(service.DesktopWallpaper() == (true, "primary"), "One-click setup reads the primary wallpaper and enables its static image");
        var desktopState = service.DesktopState();
        Check(desktopState.Enabled && desktopState.MonitorCount == 2 && desktopState.Signature == "Monitor0=primary\nMonitor1=secondary"
            && desktopState.Files.SequenceEqual(["primary", "secondary"]),
            "Multi-monitor desktop state tracks all monitors deterministically");
        var rightOuter = new WindowPlacementMath.Bounds(2560, 0, 1920, 1080);
        var rightWork = new WindowPlacementMath.Bounds(2560, 0, 1920, 1040);
        var dockRight = WindowPlacementMath.DockRelative(rightWork, rightOuter, 360);
        Check(dockRight == new WindowPlacementMath.Bounds(1560, 0, 360, 1040),
            "Dock placement on right secondary monitor uses display-relative coordinates");
        var (winFirstRel, winFirstGlobal) = WindowPlacementMath.Windowed(rightWork, rightOuter, null, 1176, 816);
        Check(winFirstRel == new WindowPlacementMath.Bounds(372, 112, 1176, 816)
            && winFirstGlobal == new WindowPlacementMath.Bounds(2932, 112, 1176, 816),
            "Windowed first open centers within a right secondary monitor without double offset");
        var (winSavedRel, winSavedGlobal) = WindowPlacementMath.Windowed(rightWork, rightOuter,
            new WindowPlacementMath.Bounds(2700, 90, 1176, 816), 1176, 816);
        Check(winSavedRel == new WindowPlacementMath.Bounds(140, 90, 1176, 816)
            && winSavedGlobal == new WindowPlacementMath.Bounds(2700, 90, 1176, 816),
            "Restoring windowed bounds on a secondary monitor preserves virtual coordinates");
        var leftOuter = new WindowPlacementMath.Bounds(-1920, -100, 1920, 1080);
        var leftWork = new WindowPlacementMath.Bounds(-1920, -52, 1920, 1032);
        var (winLeftRel, winLeftGlobal) = WindowPlacementMath.Windowed(leftWork, leftOuter,
            new WindowPlacementMath.Bounds(-1800, -100, 1000, 700), 1176, 816);
        Check(winLeftRel == new WindowPlacementMath.Bounds(120, 48, 1000, 700)
            && winLeftGlobal == new WindowPlacementMath.Bounds(-1800, -52, 1000, 700),
            "Negative-origin secondary monitor with top taskbar clamps relative to outer bounds");

        // Secondary tool window placement: distinct size & offset relative to MainWindow, strictly clamped to workArea
        var mainWork = new WindowPlacementMath.Bounds(0, 0, 1920, 1040);
        var normalOwner = new WindowPlacementMath.Bounds(330, 100, 1260, 840);
        var secNormal = WindowPlacementMath.SecondaryWindow(mainWork, normalOwner, 1180, 780, 920, 620);
        Check(secNormal != normalOwner
            && secNormal.Width <= (int)Math.Round(normalOwner.Width * 0.86) + 1
            && secNormal.Height <= (int)Math.Round(normalOwner.Height * 0.86) + 1
            && secNormal.X > normalOwner.X && secNormal.Y > normalOwner.Y
            && secNormal.X + secNormal.Width <= mainWork.X + mainWork.Width
            && secNormal.Y + secNormal.Height <= mainWork.Y + mainWork.Height,
            "Secondary window over normal MainWindow is more compact and clearly inset so owner edges peek behind");

        var smallOwner = new WindowPlacementMath.Bounds(200, 150, 940, 640);
        var secCascade = WindowPlacementMath.SecondaryWindow(mainWork, smallOwner, 1180, 780, 920, 620);
        Check(secCascade.X == smallOwner.X + 44 && secCascade.Y == smallOwner.Y + 36
            && secCascade.Width == 920 && secCascade.Height == 620,
            "Secondary window over compact MainWindow cascades (+44, +36) while keeping usable minimum dimensions");

        var cornerOwner = new WindowPlacementMath.Bounds(1000, 420, 920, 620);
        var secCorner = WindowPlacementMath.SecondaryWindow(mainWork, cornerOwner, 1180, 780, 920, 620);
        Check(secCorner != cornerOwner
            && secCorner.X >= mainWork.X && secCorner.Y >= mainWork.Y
            && secCorner.X + secCorner.Width <= mainWork.X + mainWork.Width
            && secCorner.Y + secCorner.Height <= mainWork.Y + mainWork.Height,
            "Corner-pinned MainWindow shifts secondary window opposite direction without clipping off-screen");

        var dockedOwner = new WindowPlacementMath.Bounds(1560, 0, 360, 1040);
        var secDocked = WindowPlacementMath.SecondaryWindow(mainWork, dockedOwner, 1180, 780, 920, 620);
        Check(secDocked.Width == 1180 && secDocked.Height == 780 && secDocked.X + secDocked.Width <= dockedOwner.X,
            "Side-docked MainWindow places secondary tool window cleanly in the free work area beside the dock");

        var negOwner = new WindowPlacementMath.Bounds(-1600, 40, 1200, 800);
        var secNeg = WindowPlacementMath.SecondaryWindow(leftWork, negOwner, 1180, 780, 920, 620);
        Check(secNeg != negOwner
            && secNeg.X >= leftWork.X && secNeg.Y >= leftWork.Y
            && secNeg.X + secNeg.Width <= leftWork.X + leftWork.Width
            && secNeg.Y + secNeg.Height <= leftWork.Y + leftWork.Height,
            "Negative-origin secondary monitor clamps secondary window cleanly within monitor work area");
        Check(System.Text.Json.Nodes.JsonNode.DeepEquals(config, System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath + ".previous"))),
            "One-click setup preserves the pre-change Engine configuration");
        general["user"]!["overridewallpaper"] = true;
        Check(System.Text.Json.Nodes.JsonNode.DeepEquals(config, System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath))),
            "Engine settings, lock screen, secondary monitor and other users are unchanged");
        EngineDesktopSetup.EnableAsync(service).GetAwaiter().GetResult();
        Check(File.ReadAllText(configPath + ".previous").Contains("\"overridewallpaper\":false", StringComparison.Ordinal), "Already enabled leaves the backup intact");
        var wallpaper = new WallpaperInfo { ProjectJsonPath = project };
        var missing = new WallpaperInfo { ProjectJsonPath = Path.Combine(testDirectory.FullName, "missing.json") };
        Check(service.ReadPlaylists().Count == 0, "Wallpaper Engine config may have no playlists yet");
        Check(service.Add("Test queue", true, [wallpaper, wallpaper, missing]) is { Added: 1, Unavailable: 1 }
            && service.ReadPlaylists().Single() is { Name: "Test queue", CloudManaged: false },
            "Creating an Engine list includes packaged scenes and skips unavailable files");
        Check(service.Add("Test queue", false, [wallpaper]) is { Added: 0, AlreadyPresent: 1 },
            "Adding a wallpaper twice is idempotent");
        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
        var savedBrowser = saved.RootElement.GetProperty(Environment.UserName).GetProperty("general").GetProperty("browser");
        Check(savedBrowser.GetProperty("view").GetString() == "grid"
            && savedBrowser.GetProperty("playlists")[0].GetProperty("items")[0].GetString()?.EndsWith("/scene.pkg") == true
            && File.Exists(configPath + ".previous"), "Updating playlists preserves other Engine settings and creates a backup");

        var editedConfig = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath))!;
        var lists = editedConfig[Environment.UserName]!["general"]!["browser"]!["playlists"]!.AsArray();
        var missingItem = System.Text.Json.Nodes.JsonNode.Parse("""{"file":"X:/not-installed/video.mp4","custom":42}""")!;
        lists[0]!["items"]!.AsArray().Add(missingItem.DeepClone());
        lists[0]!["settings"]!["customSetting"] = true;
        var cloudItem = System.Text.Json.Nodes.JsonNode.Parse("""
            {"name":"Cloud queue","syncid":9876543210,"items":["W:/cloud/scene.pkg"],"settings":{"delay":123},"cloudData":true}
            """)!;
        lists.Add(cloudItem.DeepClone());
        File.WriteAllText(configPath, editedConfig.ToJsonString());

        var original = service.ReadPlaylist("Test queue");
        Check(original.Items.Count == 2 && WallpaperEnginePlaylists.PlaylistItemFile(original.Items[1]) == "X:/not-installed/video.mp4",
            "Reading a native playlist includes object entries for wallpapers missing from the local library");
        service.Save(original, original.Name, [original.Items[1], original.Items[0]]);
        var reordered = service.ReadPlaylist(original.Name);
        Check(System.Text.Json.Nodes.JsonNode.DeepEquals(reordered.Items[0], missingItem),
            "Reordering preserves an entry's native representation and unknown fields");
        bool rejectedStaleEdit = false;
        try { service.Save(original, original.Name, [original.Items[0]]); }
        catch (InvalidOperationException) { rejectedStaleEdit = true; }
        Check(rejectedStaleEdit && service.ReadPlaylist(original.Name).Items.Count == 2,
            "A stale edit cannot overwrite a newer native playlist");

        service.Save(reordered, "Renamed queue", [reordered.Items[0]]);
        var renamed = service.ReadPlaylist("Renamed queue");
        Check(renamed.Items.Count == 1 && renamed.Data["settings"]!["customSetting"]!.GetValue<bool>()
            && !service.ReadPlaylists().Any(item => item.Name == original.Name),
            "Renaming and removing entries keeps playback settings and replaces the existing playlist");

        var cloud = service.ReadPlaylist("Cloud queue");
        Check(cloud.CloudManaged, "Steam Cloud IDs larger than Int32 are recognized");
        service.Save(cloud, "Cloud local copy", cloud.Items.ToArray());
        var localCopy = service.ReadPlaylist("Cloud local copy");
        Check(!localCopy.CloudManaged && localCopy.Data["syncDisabled"]!.GetValue<bool>()
            && localCopy.Data["syncid"] is null && localCopy.Data["settings"]!["delay"]!.GetValue<int>() == 123
            && System.Text.Json.Nodes.JsonNode.DeepEquals(localCopy.Items, cloud.Items)
            && System.Text.Json.Nodes.JsonNode.DeepEquals(service.ReadPlaylist(cloud.Name).Data, cloudItem),
            "Editing a Steam Cloud playlist creates a local copy and preserves the original cloud entry");
    }
    finally
    {
        foreach (string file in new[] { executable, configPath, configPath + ".previous", project, package })
            File.Delete(file);
        testDirectory.Delete();
    }
}

static ClassificationInput Input(string id, string title, string type, string author) =>
    new(id, id, title, null, type, ["Anime"], [], author, null);

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException("Failed: " + name);
}

static void CheckRejected(string json, string name)
{
    try { ClassificationRules.Parse(json); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Failed: " + name);
}

static async Task InspectLibraryAsync(string workshop, string ruleFile, bool fetchAuthors, bool direct, string? auditFile)
{
    var store = new ClassificationStore(Path.GetDirectoryName(Path.GetFullPath(ruleFile))!, ruleFile);
    var rules = ClassificationRules.Parse(ClassificationStore.ReadRuleText(ruleFile));
    var wallpapers = new WallpaperEngineService(new SteamLibraryService()).ScanWallpapers(workshop);
    string? originalProfile = Environment.GetEnvironmentVariable(LocalDataPaths.ProfileVariable);
    Environment.SetEnvironmentVariable(LocalDataPaths.ProfileVariable, Path.GetDirectoryName(Path.GetFullPath(ruleFile)));
    Dictionary<string, WallpaperMetadata> localMetadata;
    try { localMetadata = new FavoritesService().GetAllMetadataMap(); }
    finally { Environment.SetEnvironmentVariable(LocalDataPaths.ProfileVariable, originalProfile); }
    var cache = store.ReadWorkshopCache();
    if (fetchAuthors)
    {
        await SteamWorkshopCatalog.RefreshAsync(wallpapers.Select(item => item.WorkshopId).OfType<string>(), cache,
            store.SaveWorkshopCache, new Progress<string>(Console.WriteLine), CancellationToken.None, direct);
    }
    var inputs = wallpapers.Select(item =>
    {
        var metadata = item.WorkshopId is { } id ? cache.Items.GetValueOrDefault(id) : null;
        var combinedTags = item.WorkshopTags.Concat(metadata?.Tags ?? []).ToArray();
        item.WorkshopRating = WallpaperContentRatings.FromTags(combinedTags);
        (item.RefinedRating, item.RatingSource) = localMetadata.GetValueOrDefault(item.ProjectJsonPath!)?.ResolveRefinedRating() ?? default;
        return new ClassificationInput(item.ProjectJsonPath!, item.WorkshopId, item.Title ?? "", item.Alias,
            item.WallpaperType, combinedTags, [],
            metadata?.AuthorId, metadata?.AuthorId is { } authorId ? cache.Names.GetValueOrDefault(authorId) : item.ProjectAuthor);
    }).ToArray();
    var timer = System.Diagnostics.Stopwatch.StartNew();
    var index = new ClassificationIndex(inputs, rules);
    Console.WriteLine($"Indexed {inputs.Length} items in {timer.ElapsedMilliseconds} ms.");
    var tags = inputs.Select(item => index.GetTags(item.Key).ToArray()).ToArray();
    if (auditFile is not null)
    {
        var entries = inputs.Zip(tags, (item, matches) => new
        {
            item.WorkshopId, item.Title, item.AuthorId, item.Type,
            Works = matches.Where(tag => tag.Key.Kind == FacetKind.Work)
                .Select(tag => new { tag.Key.Id, tag.Name, tag.Evidence }),
            Characters = matches.Where(tag => tag.Key.Kind == FacetKind.Character)
                .Select(tag => new { tag.Key.Id, tag.Name, tag.Evidence })
        });
        await using var file = File.Create(auditFile);
        await System.Text.Json.JsonSerializer.SerializeAsync(file, entries, ClassificationRules.JsonOptions);
    }
    Console.WriteLine($"Works: {tags.Count(item => item.Any(tag => tag.Key.Kind == FacetKind.Work))}; roles: "
        + $"{tags.Count(item => item.Any(tag => tag.Key.Kind == FacetKind.Character))}; scenery: "
        + $"{tags.Count(item => item.Any(tag => tag.Key.Kind == FacetKind.Scenery))}.");
    Console.WriteLine($"Author IDs: {inputs.Count(item => item.AuthorId is not null)}; author names: "
        + $"{inputs.Count(item => !string.IsNullOrWhiteSpace(item.AuthorName))}; frequent title keywords: {index.FrequentKeywords.Count}.");
    Console.WriteLine("Most frequent works: " + string.Join(" | ", index.Options(FacetKind.Work,
        inputs.Select(item => item.Key), [], limit: 12)));
    var allKeys = inputs.Select(item => item.Key).ToArray();
    var wallpapersByPath = wallpapers.ToDictionary(item => item.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
    int PriorityOf(string key) => ClassificationFolderCover.PriorityOf(wallpapersByPath[key]);
    var workOptions = index.Options(FacetKind.Work, allKeys, [], limit: int.MaxValue, coverPriority: (_, key) => PriorityOf(key));
    var rootFolders = new ClassificationFolderContents(workOptions);
    Console.WriteLine($"Root by work: {rootFolders.Folders.Length} folders, {rootFolders.Singles.Count} distinct singleton wallpapers.");
    Check(rootFolders.Folders.All(folder => folder.CoverWallpaperKey == allKeys
            .Where(key => index.Matches(key, [folder.Key])).OrderBy(PriorityOf).First()),
        "Every real work folder uses its first eligible wallpaper at the preferred rating");
    var coverRatings = rootFolders.Folders.GroupBy(folder => wallpapersByPath[folder.CoverWallpaperKey!].EffectiveRating)
        .OrderBy(group => group.Key).Select(group => $"{group.Key}: {group.Count()}");
    Console.WriteLine("Work folder cover ratings: " + string.Join(", ", coverRatings));
    var work = workOptions.FirstOrDefault(option => option.Key.Id.Length > 0);
    if (work is null) return;
    var workKeys = allKeys.Where(key => index.Matches(key, [work.Key])).ToArray();
    var author = index.Options(FacetKind.Author, workKeys, [work.Key]).FirstOrDefault(option => option.Key.Id.Length > 0);
    if (author is null) return;
    var authorKeys = workKeys.Where(key => index.Matches(key, [work.Key, author.Key])).ToArray();
    var type = index.Options(FacetKind.Type, authorKeys, [work.Key, author.Key]).First();
    var count = allKeys.Count(key => index.Matches(key, [work.Key, author.Key, type.Key]));
    Check(count == type.Count && count > 0 && count == allKeys.Count(key => index.Matches(key, [type.Key, author.Key, work.Key])),
        "Real library facet counts are consistent across filter orders");
    Console.WriteLine($"Real library work → creator → type: {workKeys.Length} → {authorKeys.Length} → {count}.");
    foreach (var option in workOptions.Where(option => option.Key.Id.Length > 0))
    {
        var inWork = allKeys.Where(key => index.Matches(key, [option.Key])).ToArray();
        var characters = index.Options(FacetKind.Character, inWork, [option.Key]);
        if (characters.Count == 0) continue;
        var character = characters[0];
        Check(inWork.Count(key => index.Matches(key, [option.Key, character.Key])) == character.Count,
            "Real library character counts follow the selected work");
        Console.WriteLine($"Real library work → character: {option.Name} ({inWork.Length}) → {character.Name} ({character.Count}).");
        break;
    }
}
