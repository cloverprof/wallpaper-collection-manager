using WallArchivist.Services;

internal static class WorkshopDiscoveryChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. ParseWorkshopIds: extracts explicit links, steam://, workshop:, bare 9-10 digit IDs; rejects non-workshop URLs, 431960, dates, resolutions, SteamID64s
        string messyPaste = """
            推荐几个壁纸（来自 https://www.bilibili.com/video/av987654321 和 https://store.steampowered.com/app/431960 ）：
            1) https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806&searchtext=jinhsi
            2) https://steamcommunity.com/workshop/filedetails/?id=2981268808
            3) steam://url/CommunityFilePage/3562477734
            4) workshop:3786625794
            5) 裸 ID：3123456789 重复的 3262683806
            作者主页 https://steamcommunity.com/profiles/76561198863873739 分辨率 1920x1080 2560x1440 日期 20261211 AppID 431960
            """;

        var parsed = WorkshopSubscriptions.ParseWorkshopIds(messyPaste);
        ulong[] expected = [3262683806UL, 2981268808UL, 3562477734UL, 3786625794UL, 3123456789UL];
        check(parsed.Ids.SequenceEqual(expected),
            $"ParseWorkshopIds extracts valid Workshop IDs in order and ignores non-Workshop URLs/dates/resolutions/SteamID64s (got: {string.Join(",", parsed.Ids)})");
        check(parsed.IgnoredTokens >= 2,
            "ParseWorkshopIds counts ignored non-Workshop numeric tokens");

        // 2. ParseBatchSearchQueries
        string batchText = """
            1. 鸣潮 今汐 4K
            - 碧蓝航线 新泽西
            • 鸣潮 今汐 4K
            https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806

            2) 摇曳露营 志摩凛
            """;
        var queries = WorkshopSubscriptions.ParseBatchSearchQueries(batchText);
        check(queries.SequenceEqual(["鸣潮 今汐 4K", "碧蓝航线 新泽西", "摇曳露营 志摩凛"]),
            $"ParseBatchSearchQueries strips list markers, URL-only lines, blanks, and duplicates (got: {string.Join("|", queries)})");

        // 3. CleanWorkshopDescription
        string rawDesc = "[h1]Title[/h1]\n[img]https://example.com/a.png[/img]\n[b]4K 60FPS[/b]  [url=https://a.b]Link[/url] &amp; Audio";
        string cleaned = WorkshopSubscriptions.CleanWorkshopDescription(rawDesc, maxLength: 80);
        check(cleaned == "Title\n4K 60FPS Link & Audio",
            $"CleanWorkshopDescription strips BBCode blocks/tags and normalizes spacing (got: {cleaned})");

        // 4. ExtractTypeAndResolution
        var (type1, res1) = WorkshopSubscriptions.ExtractTypeAndResolution(["Wallpaper", "Video", "Anime", "2560 x 1440", "Mature"]);
        check(type1 == "video" && res1 == "2560 x 1440",
            "ExtractTypeAndResolution identifies Wallpaper Engine type and resolution tags");

        // 5. BuildResizedPreviewUrl
        string rawPreview = "https://images.steamusercontent.com/ugc/12345/ABCDE/";
        string resized = WorkshopSubscriptions.BuildResizedPreviewUrl(rawPreview, 320, 200);
        check(resized == "https://images.steamusercontent.com/ugc/12345/ABCDE/?imw=320&imh=200&ima=fit&impolicy=Letterbox",
            "BuildResizedPreviewUrl appends Steam CDN resize parameters cleanly");
        check(WorkshopSubscriptions.BuildResizedPreviewUrl(resized, 320, 200) == resized,
            "BuildResizedPreviewUrl is idempotent when imw= is already present");

        // 6. WorkshopCandidateSelection: autoSubscribeFirst & DirectSubscribeLinks filter enforcement
        var installedItem = MakeRemoteItem(1001, "video", 10L * 1024 * 1024, subscribed: false);
        var oversizedVideo = MakeRemoteItem(1002, "video", 250L * 1024 * 1024, subscribed: false);
        var wrongTypeScene = MakeRemoteItem(1003, "scene", 20L * 1024 * 1024, subscribed: false);
        var compliantVideo = MakeRemoteItem(1004, "video", 45L * 1024 * 1024, subscribed: false);
        var subscribedVideo = MakeRemoteItem(1005, "video", 15L * 1024 * 1024, subscribed: true);

        var capFilter = new WorkshopCandidateFilter(
            AllowedTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "video" },
            MaxFileSizeBytes: 100L * 1024 * 1024);
        check(capFilter.HasRestrictions, "WorkshopCandidateFilter.HasRestrictions detects type/size restrictions");

        var firstPick = WorkshopCandidateSelection.SelectFirstCompliant(
            [installedItem, oversizedVideo, wrongTypeScene, compliantVideo],
            capFilter,
            id => id == 1001);
        check(firstPick.Selected?.Id == 1004 && firstPick.AlreadyOwnedCount == 1 && firstPick.FilteredOutCount == 2,
            "SelectFirstCompliant skips locally installed, oversized, and wrong-type candidates to pick first compliant item");

        var nonePick = WorkshopCandidateSelection.SelectFirstCompliant(
            [oversizedVideo, wrongTypeScene],
            capFilter,
            _ => false);
        check(nonePick.Selected is null && nonePick.FilteredOutCount == 2,
            "SelectFirstCompliant returns null and reports FilteredOutCount when all items violate filters");

        var batchPick = WorkshopCandidateSelection.SelectCompliantBatch(
            [installedItem, oversizedVideo, wrongTypeScene, compliantVideo, compliantVideo, subscribedVideo],
            capFilter,
            id => id == 1001);
        check(batchPick.EligibleIds.SequenceEqual([1004UL]) && batchPick.AlreadyOwnedCount == 2 && batchPick.FilteredOutCount == 2,
            "SelectCompliantBatch deduplicates and excludes owned, oversized, and wrong-type items");

        var grouped = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase)
        {
            ["q1"] = [oversizedVideo, compliantVideo],
            ["q2"] = [wrongTypeScene]
        };
        var perQueryPick = WorkshopCandidateSelection.SelectCompliantFirstPerQuery(
            grouped, ["q1", "q2"], capFilter, _ => false, out var chosenForUi);
        check(perQueryPick.EligibleIds.SequenceEqual([1004UL]) && perQueryPick.FilteredOutCount == 1 && chosenForUi.Count == 2,
            "SelectCompliantFirstPerQuery picks first compliant fallback within query and counts skipped query");

        // 7. IsAppCollection: requires consumerApp == 431960 (Wallpaper Engine) before expanding Steam Workshop collections
        check(WorkshopSubscriptions.IsAppCollection(431960u, 2, 5)
            && !WorkshopSubscriptions.IsAppCollection(730u, 2, 5)
            && !WorkshopSubscriptions.IsAppCollection(431960u, 0, 5)
            && !WorkshopSubscriptions.IsAppCollection(431960u, 2, 0),
            "IsAppCollection only expands non-empty collections belonging to Wallpaper Engine (AppId 431960)");
    }

    private static WorkshopRemoteItem MakeRemoteItem(ulong id, string type, long bytes, bool subscribed) =>
        new(id, $"Item {id}", "", 0, 0, 0, bytes, 10, 0, 0.9f, 100, 50,
            [type], "", WallpaperContentRating.Everyone, type, "1920x1080", null, subscribed, false);
}
