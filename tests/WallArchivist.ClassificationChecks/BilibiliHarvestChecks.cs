using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using WallArchivist.Classification;
using WallArchivist.Services;

internal static class BilibiliHarvestChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunQrEncoderChecks(check);
        RunDpapiSessionAndApiClientChecks(check).GetAwaiter().GetResult();
        RunClassifierAndFakeShareChecks(check);
        RunTitleCleaningIdAndAliasChecks(check);
        RunCoordinatorPipelineAndDryRunChecks(check).GetAwaiter().GetResult();
        RunAiBridgeAndHistoryChecks(check).GetAwaiter().GetResult();
        RunUnlimitedScanLimitChecks(check).GetAwaiter().GetResult();
        RunTask14TimeoutAndRealDataRegressionChecks(check).GetAwaiter().GetResult();
        RunTask17SpeedConcurrencyAndPipelineOrderChecks(check).GetAwaiter().GetResult();
        RunWaveB1RegressionChecks(check).GetAwaiter().GetResult();
        RunRound2CheckpointResumeAndLruChecks(check).GetAwaiter().GetResult();
        Console.WriteLine("Bilibili harvest checks passed.");
    }

    private static void RunQrEncoderChecks(Action<bool, string> check)
    {
        const string biliLoginUrl =
            "https://passport.bilibili.com/h5-app/passport/login/scan?navhide=1&qrcode_key=4f8a9c1234567890abcdef1234567890";

        var qr = QrCodeEncoder.Encode(biliLoginUrl);
        check(qr.Version >= 4 && qr.Size == qr.Version * 4 + 17 && qr.Modules.Length == qr.Size * qr.Size,
            $"QR encoder produces valid ISO matrix for Bilibili login URL (V{qr.Version}, {qr.Size}x{qr.Size})");

        // Verify all 3 finder patterns (7x7 outer ring dark, 5x5 inner ring light, 3x3 center dark)
        bool FinderIntact(QrCodeMatrix m, int ox, int oy)
        {
            for (int y = 0; y < 7; y++)
            {
                for (int x = 0; x < 7; x++)
                {
                    int dist = Math.Max(Math.Abs(x - 3), Math.Abs(y - 3));
                    bool expected = dist != 2;
                    if (m.GetModule(ox + x, oy + y) != expected) return false;
                }
            }
            return true;
        }

        check(FinderIntact(qr, 0, 0) && FinderIntact(qr, qr.Size - 7, 0) && FinderIntact(qr, 0, qr.Size - 7),
            "QR matrix preserves all 3 finder patterns");

        int darkCount = qr.Modules.Count(m => m);
        double darkRatio = darkCount / (double)qr.Modules.Length;
        check(darkRatio is > 0.25 and < 0.75, $"QR matrix has balanced dark/light ratio ({darkRatio:P1})");

        var qrAgain = QrCodeEncoder.Encode(biliLoginUrl);
        check(qr.Modules.SequenceEqual(qrAgain.Modules), "QR encoder is deterministic");

        // Long V10+ payload (tests 16-bit length header & V7+ version information bits)
        string longUrl = biliLoginUrl + "&extra=" + new string('a', 140);
        var qrLong = QrCodeEncoder.Encode(longUrl);
        check(qrLong.Version >= 10 && FinderIntact(qrLong, 0, 0),
            $"QR encoder handles V10+ multi-block payloads cleanly (V{qrLong.Version})");

        byte[] bgra = qr.RenderBgraPixels(modulePixelSize: 4, quietZoneModules: 4, out int pw, out int ph);
        check(pw == (qr.Size + 8) * 4 && ph == pw && bgra.Length == pw * ph * 4,
            "QR matrix renders pixel-accurate BGRA buffer with quiet zone");

        byte[] bmp = qr.RenderBmpBytes(modulePixelSize: 4, quietZoneModules: 4);
        check(bmp.Length > 54 && bmp[0] == (byte)'B' && bmp[1] == (byte)'M',
            "QR matrix renders valid offline 24-bit BMP bytes");
    }

    private static async Task RunDpapiSessionAndApiClientChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-dpapi-");
        try
        {
            // 1. DPAPI session store round-trip & plaintext non-exposure check
            var store = new BilibiliSessionStore(tempDir.FullName);
            check(!store.HasSavedSession && store.Load() is null, "Fresh profile has no saved Bilibili session");

            var session = new BilibiliSessionData("secret_sess_token_abc123", "csrf_jct_999", "88481234", DateTimeOffset.UtcNow);
            store.Save(session);
            check(store.HasSavedSession && File.Exists(Path.Combine(tempDir.FullName, BilibiliSessionStore.FileName)),
                "Session saved into bilibili-session.local.dat");

            byte[] rawDisk = File.ReadAllBytes(store.SessionFilePath);
            string diskAscii = Encoding.UTF8.GetString(rawDisk);
            check(!diskAscii.Contains("secret_sess_token_abc123", StringComparison.Ordinal)
                && !diskAscii.Contains("csrf_jct_999", StringComparison.Ordinal),
                "DPAPI-encrypted session file on disk NEVER contains plaintext SESSDATA or bili_jct");

            var loaded = store.Load();
            check(loaded is not null
                && loaded.SessData == session.SessData
                && loaded.BiliJct == session.BiliJct
                && loaded.DedeUserId == session.DedeUserId,
                "DPAPI session round-trips identically for CurrentUser");

            store.Delete();
            check(!store.HasSavedSession && store.Load() is null,
                "1-click Logout deletes bilibili-session.local.dat cleanly");

            // 2. WBI key signing verification against documented reference keys
            string mixin = BilibiliWbiSigner.ComputeMixinKey(
                "7cd084941338484aae1ad9425b84077c",
                "4932caff0ff746eab6f01bf08b70ac45");
            check(mixin == "ea1db124af3c7062474693fa704f4ff8",
                $"WBI mixin key matches official permutation table (got {mixin})");
            string signed = BilibiliWbiSigner.SignQuery(
                new Dictionary<string, string> { ["foo"] = "114", ["bar"] = "514", ["zab"] = "1919810" },
                mixin,
                unixTimestampSeconds: 1702204169);
            check(signed == "bar=514&foo=114&wts=1702204169&zab=1919810&w_rid=8f6f2b5b3d485fe1886cec6a0be8c5d4",
                $"WBI query signing produces exact expected w_rid (got {signed})");

            // 3. Offline HTTP mock client: QR generate -> poll Waiting/Scanned/Success -> nav -> watch later -> pinned comment degradation -> cleanup form
            int pollStep = 0;
            bool failPinnedComment = false;
            var recordedRequests = new List<(HttpMethod Method, string Url, string? Cookie, string? Body)>();

            using var handler = new FakeHttpHandler(async req =>
            {
                string url = req.RequestUri!.ToString();
                string? cookie = req.Headers.TryGetValues("Cookie", out var cVals) ? string.Join("; ", cVals) : null;
                string? body = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
                recordedRequests.Add((req.Method, url, cookie, body));

                if (url.Contains("/qrcode/generate"))
                {
                    return JsonResp("""{"code":0,"data":{"url":"https://passport.bilibili.com/h5-app/passport/login/scan?qrcode_key=testkey123","qrcode_key":"testkey123"}}""");
                }
                if (url.Contains("/qrcode/poll"))
                {
                    pollStep++;
                    if (pollStep == 1)
                        return JsonResp("""{"code":0,"data":{"code":86101,"message":"未扫码"}}""");
                    if (pollStep == 2)
                        return JsonResp("""{"code":0,"data":{"code":86090,"message":"已扫码"}}""");
                    var okResp = JsonResp("""{"code":0,"data":{"code":0,"url":"https://www.bilibili.com/?DedeUserID=424242&SESSDATA=mock_sess&bili_jct=mock_csrf"}}""");
                    okResp.Headers.Add("Set-Cookie", "SESSDATA=mock_sess_cookie; Path=/; HttpOnly");
                    okResp.Headers.Add("Set-Cookie", "bili_jct=mock_csrf_cookie; Path=/");
                    okResp.Headers.Add("Set-Cookie", "DedeUserID=424242; Path=/");
                    return okResp;
                }
                if (url.Contains("/x/web-interface/nav"))
                {
                    return JsonResp("""{"code":0,"data":{"isLogin":true,"mid":424242,"uname":"WallTester","face":"http://i0.hdslb.com/bfs/face/demo.jpg","wbi_img":{"img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"}}}""");
                }
                if (url.Contains("/x/v2/history/toview/web"))
                {
                    return JsonResp("""{"code":0,"data":{"list":[{"aid":1001,"bvid":"BV1aa411c7mD","title":"【4K动态壁纸】守岸人","pic":"http://i0.hdslb.com/bfs/archive/a.jpg","desc":"Wallpaper Engine 分享","tname":"数码","duration":30,"owner":{"mid":99,"name":"壁纸君"}}]}}""");
                }
                if (url.Contains("/x/v2/reply/wbi/main"))
                {
                    if (failPinnedComment)
                        return new HttpResponseMessage((HttpStatusCode)412) { Content = new StringContent("""{"code":-352,"message":"风控校验失败"}""") };
                    return JsonResp("""{"code":0,"data":{"top":{"upper":{"content":{"message":"工坊ID：3262683806 欢迎自取"}}}}}""");
                }
                if (url.Contains("/x/v2/history/toview/del") || url.Contains("/x/v3/fav/resource/batch-del"))
                {
                    return JsonResp("""{"code":0,"message":"0"}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new BilibiliApiClient(tempDir.FullName, handler, minRequestInterval: TimeSpan.Zero);
            var qrGen = await client.GenerateQrCodeAsync(CancellationToken.None);
            check(qrGen.QrcodeKey == "testkey123" && qrGen.QrMatrix.Size >= 21,
                "BilibiliApiClient.GenerateQrCodeAsync parses qrcode_key and renders offline QR matrix");

            var p1 = await client.PollQrCodeAsync(qrGen.QrcodeKey, CancellationToken.None);
            var p2 = await client.PollQrCodeAsync(qrGen.QrcodeKey, CancellationToken.None);
            var p3 = await client.PollQrCodeAsync(qrGen.QrcodeKey, CancellationToken.None);
            check(p1.State == BilibiliQrPollState.Waiting
                && p2.State == BilibiliQrPollState.Scanned
                && p3.State == BilibiliQrPollState.Success
                && client.IsLoggedIn
                && File.Exists(store.SessionFilePath),
                "PollQrCodeAsync transitions Waiting -> Scanned -> Success and persists DPAPI session");

            var acc = await client.GetAccountInfoAsync(CancellationToken.None);
            check(acc.IsLoggedIn && acc.Mid == 424242 && acc.Nickname == "WallTester"
                && acc.AvatarUrl.StartsWith("https://", StringComparison.Ordinal),
                "GetAccountInfoAsync reads logged-in profile and upgrades avatar URL to HTTPS");

            var watchLater = await client.GetWatchLaterAsync(CancellationToken.None);
            check(watchLater.Count == 1 && watchLater[0].Aid == 1001 && watchLater[0].Bvid == "BV1aa411c7mD",
                "GetWatchLaterAsync parses watch-later items cleanly");

            string? pinnedOk = await client.GetPinnedCommentTextAsync(1001, CancellationToken.None);
            check(pinnedOk is not null && pinnedOk.Contains("3262683806"),
                "GetPinnedCommentTextAsync fetches WBI-signed upper pinned comment");

            failPinnedComment = true;
            string? pinnedBlocked = await client.GetPinnedCommentTextAsync(1001, CancellationToken.None);
            check(pinnedBlocked is null,
                "GetPinnedCommentTextAsync degrades cleanly to null on -352 / HTTP 412 without throwing or bypassing");

            var delWl = await client.RemoveFromWatchLaterAsync(1001, CancellationToken.None);
            var delFav = await client.RemoveFromFavoriteFolderAsync(1001, 555666, CancellationToken.None);
            check(delWl.Success && delFav.Success, "Cleanup POST endpoints succeed against mock Bilibili API");
            check(recordedRequests.Any(r => r.Url.Contains("toview/del") && r.Body is not null && r.Body.Contains("aid=1001") && r.Body.Contains("csrf=mock_csrf_cookie"))
                && recordedRequests.Any(r => r.Url.Contains("batch-del") && r.Body is not null && r.Body.Contains("resources=1001%3A2") && r.Body.Contains("media_id=555666") && r.Body.Contains("csrf=mock_csrf_cookie")),
                "Cleanup POST requests send exact aid/resources/media_id and bili_jct CSRF form parameters");

            client.Logout();
            check(!client.IsLoggedIn && !File.Exists(store.SessionFilePath),
                "BilibiliApiClient.Logout clears memory state and removes DPAPI session file");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunClassifierAndFakeShareChecks(Action<bool, string> check)
    {
        // 1. Genuine wallpaper videos vs non-wallpaper videos vs compilations
        var genuine1 = MakeVideo(1, "BV1genuine001", "【4K动态壁纸】鸣潮 守岸人 星海落幕 | Wallpaper Engine", desc: "小红车壁纸分享");
        var genuine2 = MakeVideo(2, "BV1genuine002", "绝美赛博夜景", desc: "链接：https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806");
        check(BilibiliHarvestMatcher.ClassifyVideoSource(genuine1) == BilibiliVideoClassification.GenuineSingleWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(genuine2) == BilibiliVideoClassification.GenuineSingleWallpaper,
            "Genuine Wallpaper Engine share videos classify as GenuineSingleWallpaper");

        var nonWp1 = MakeVideo(3, "BV1normal0001", "罗翔说刑法：张三为什么总是倒霉", desc: "普法日常分享");
        var nonWp2 = MakeVideo(4, "BV1normal0002", "黑神话悟空 全Boss无伤通关攻略", desc: "动作游戏攻略");
        var nonWp3 = MakeVideo(5, "BV1normal0003", "ASMR 助眠掏耳低语", desc: "戴上耳机睡个好觉");
        check(BilibiliHarvestMatcher.ClassifyVideoSource(nonWp1) == BilibiliVideoClassification.IgnoredNonWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(nonWp2) == BilibiliVideoClassification.IgnoredNonWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(nonWp3) == BilibiliVideoClassification.IgnoredNonWallpaper,
            "Ordinary non-wallpaper videos classify as IgnoredNonWallpaper");

        var compNoIds = MakeVideo(6, "BV1comp000001", "【小红车】精选10张神仙动态壁纸合集推荐！", desc: "每张都很惊艳，喜欢的点赞三连");
        var compMultiIds = MakeVideo(7, "BV1comp000002", "【动态壁纸合集】3张守岸人壁纸推荐",
            desc: "1. https://steamcommunity.com/sharedfiles/filedetails/?id=3262683801\n2. https://steamcommunity.com/sharedfiles/filedetails/?id=3262683802\n3. https://steamcommunity.com/sharedfiles/filedetails/?id=3262683803");
        check(BilibiliHarvestMatcher.ClassifyVideoSource(compNoIds) == BilibiliVideoClassification.SuspectedCompilation,
            "Compilation video without multiple explicit Workshop IDs is flagged as SuspectedCompilation");
        check(BilibiliHarvestMatcher.ClassifyVideoSource(compMultiIds) == BilibiliVideoClassification.GenuineSingleWallpaper,
            "Compilation video WITH multiple explicit Workshop IDs stays actionable (all IDs extracted)");

        // 2. Fake / Cloud-only share detector
        var quarkBait = MakeVideo(8, "BV1fake000001", "【4K动态壁纸】绝美夜景壁纸免费自取",
            desc: "高清原图和视频已整理到夸克网盘：https://pan.quark.cn/s/abc123xyz 关注公众号领更多",
            pinned: "链接放这里了：pan.baidu.com/s/1demoXYZ 提取码：6666");
        var fakeInfo = BilibiliHarvestMatcher.DetectFakeOrCloudShare(quarkBait);
        check(fakeInfo.HasCloudBait
            && fakeInfo.CloudLinks.Any(l => l.Contains("pan.quark.cn/s/abc123xyz"))
            && fakeInfo.CloudLinks.Any(l => l.Contains("pan.baidu.com/s/1demoXYZ"))
            && fakeInfo.MatchedKeywords.Any(k => k.Contains("夸克网盘")),
            "Fake/cloud-only detector catches Quark/Baidu links and bait phrases cleanly");

        var bucketFake = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolvedItems: [],
            fakeInfo,
            rankedCandidates: [MakeRanked(3999000001UL, "Unrelated", visualScore: 0.42f)],
            isAlreadyOwned: _ => false);
        check(bucketFake == BilibiliHarvestBucket.SuspectedFakeCloudOnly,
            "Cloud-bait video with no Workshop ID and visual score < 0.65 classifies as SuspectedFakeCloudOnly");

        // Same video if it HAS a genuine explicit Workshop ID -> HighConfidence (NOT fake!)
        var genuineItem = MakeWorkshopItem(3262683806UL, "绝美夜景", "mock://a");
        var bucketGenuineWithId = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolvedItems: [genuineItem],
            fakeInfo,
            rankedCandidates: [MakeRanked(3262683806UL, "绝美夜景", visualScore: 0.90f, exactId: true)],
            isAlreadyOwned: _ => false);
        check(bucketGenuineWithId == BilibiliHarvestBucket.HighConfidence,
            "Video with explicit Steam Workshop ID is NEVER misclassified as fake even if cloud words appear");

        // Cloud bait that still passes visual match >= 0.65 -> NeedsReview / HighConfidence, NOT fake!
        var bucketVisualBypass = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolvedItems: [],
            fakeInfo,
            rankedCandidates: [MakeRanked(3262683806UL, "绝美夜景", visualScore: 0.70f)],
            isAlreadyOwned: _ => false);
        check(bucketVisualBypass == BilibiliHarvestBucket.NeedsReview,
            "Cloud-bait video with visual match >= 0.65 bypasses SuspectedFakeCloudOnly into NeedsReview");
    }

    private static void RunTitleCleaningIdAndAliasChecks(Action<bool, string> check)
    {
        // 1. Direct multi-ID extraction & noise exclusion (BV, av, UID, QQ group, dates)
        var multiIdVideo = MakeVideo(
            10,
            "BV1multi00001",
            "【4K动态壁纸】流萤双版本",
            desc: "BV1multi00001 av987654321 UID:1234567890 QQ群：888777666 日期20261219\n工坊ID：3262683806、3262683807",
            pinned: "直达链接 https://steamcommunity.com/sharedfiles/filedetails/?id=3262683808");
        var extracted = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(multiIdVideo);
        check(extracted.HasExplicitId
            && extracted.ExplicitIds.SequenceEqual([3262683806UL, 3262683807UL, 3262683808UL]),
            $"Multi-ID extractor extracts all 3 Workshop IDs while rejecting BV/av/UID/QQ/date (got: {string.Join(",", extracted.ExplicitIds)})");

        // 2. Bilibili title cleaning
        var cleaned = BilibiliTitleCleaner.Clean("【4K动态壁纸】小红车 鸣潮 守岸人 星海落幕 | 超清 60帧 免费 自制 #动态壁纸 #WallpaperEngine");
        check(cleaned.CleanedQuery.Contains("鸣潮")
            && cleaned.CleanedQuery.Contains("守岸人")
            && !cleaned.CleanedQuery.Contains("小红车")
            && !cleaned.CleanedQuery.Contains("60帧")
            && !cleaned.CleanedQuery.Contains("#动态壁纸"),
            $"BilibiliTitleCleaner strips clickbait/hashtags while keeping core work/character title (got '{cleaned.CleanedQuery}')");

        // 3. Tier 3 cross-language & character/work alias recall
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "waves",
              "name": "鸣潮",
              "aliases": ["Wuthering Waves", "WuWa"],
              "characters": [
                { "id": "shore", "name": "守岸人", "aliases": ["The Shorekeeper", "Shorekeeper"] }
              ]
            }
          ]
        }
        """);

        string[] aliasQueries = BilibiliHarvestMatcher.BuildAliasExpandedQueries(
            rawTitle: "【4K动态壁纸】鸣潮 守岸人 静谧星海",
            cleanedTitle: "鸣潮 守岸人 静谧星海",
            tags: ["鸣潮", "动态壁纸"],
            rules: rules,
            alreadyTriedQueries: ["鸣潮 守岸人 静谧星海"],
            maxQueries: 5);

        check(aliasQueries.Contains("守岸人", StringComparer.OrdinalIgnoreCase)
            && aliasQueries.Any(q => q.Contains("Shorekeeper", StringComparison.OrdinalIgnoreCase)),
            $"Tier 3 alias recall expands '鸣潮 守岸人' into compact CN + EN aliases (got: {string.Join(" | ", aliasQueries)})");
    }

    private static async Task RunCoordinatorPipelineAndDryRunChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-coord-");
        try
        {
            const int w = 256, h = 144;
            byte[] artA = MakeArtwork(w, h, seed: 11);
            byte[] artB = MakeArtwork(w, h, seed: 22);
            byte[] artC = MakeArtwork(w, h, seed: 33);
            byte[] artBNoisy = BlendArtwork(artB, artA, alpha: 0.64f); // Triggers V2.1 NeedsReview guard (medium visual score 0.55..0.77)
            byte[] artOcrTrigger = (byte[])artB.Clone();

            var rules = ClassificationRules.Parse("""
            {
              "version": 1,
              "works": [
                {
                  "id": "waves",
                  "name": "鸣潮",
                  "aliases": ["Wuthering Waves"],
                  "characters": [
                    { "id": "shore", "name": "守岸人", "aliases": ["The Shorekeeper"] }
                  ]
                }
              ]
            }
            """);

            var itemDirect = MakeWorkshopItem(3100000001UL, "今汐 4K", "mock://art/a");
            var itemRenamedEn = MakeWorkshopItem(3100000002UL, "Shorekeeper Starlight 4K", "mock://art/a");
            var itemOcr = MakeWorkshopItem(3100000003UL, "Hidden Title Wallpaper", "mock://art/b");
            var itemOwned = MakeWorkshopItem(3100000004UL, "Already Owned Scenic", "mock://art/a");
            var itemReview1 = MakeWorkshopItem(3100000005UL, "夜雨都市 A", "mock://art/b-noisy");
            var itemReview2 = MakeWorkshopItem(3100000006UL, "夜雨都市 B", "mock://art/c");
            var itemReview3 = MakeWorkshopItem(3100000007UL, "夜雨都市 C", "mock://art/a");
            var itemWrong = MakeWorkshopItem(3100000008UL, "Unrelated Car", "mock://art/c");

            var videos = new[]
            {
                // 1. Tier 1 Direct ID (pinned comment supplies ID!)
                MakeVideo(101, "BV1test000001", "【4K动态壁纸】今汐 踏雪寻梅", cover: "mock://art/a", desc: "小红车分享"),
                // 2. Tier 3 Renamed Workshop Upload (CN title -> EN alias "Shorekeeper" recalls itemRenamedEn!)
                MakeVideo(102, "BV1test000002", "【4K动态壁纸】鸣潮 守岸人 静谧星海", cover: "mock://art/a", desc: "Wallpaper Engine 自用"),
                // 3. Tier 4 Cover OCR Fallback (generic title, cover OCR reveals Workshop ID)
                MakeVideo(103, "BV1test000003", "【动态壁纸】无题神秘壁纸", cover: "mock://art/ocr-trigger", desc: "小红车"),
                // 4. Already Owned in local library!
                MakeVideo(104, "BV1test000004", "【动态壁纸】已入库风景", cover: "mock://art/a", desc: "工坊ID：3100000004"),
                // 5. Suspected Fake / Cloud-Only Share
                MakeVideo(105, "BV1test000005", "【4K动态壁纸】绝美云端壁纸", cover: "mock://art/a", desc: "夸克网盘免费领：https://pan.quark.cn/s/fake999 私信领提取码"),
                // 6. NeedsReview (medium visual score 0.55..0.77, top 3 switchable!)
                MakeVideo(106, "BV1test000006", "【4K动态壁纸】夜雨都市", cover: "mock://art/b", desc: "Wallpaper Engine"),
                // 7. SuspectedCompilation (no multi-IDs -> auto-cleanup MUST stay unchecked!)
                MakeVideo(107, "BV1test000007", "【小红车】精选10张壁纸合集推荐", cover: "mock://art/b", desc: "合集分享"),
                // 8. IgnoredNonWallpaper (MUST NEVER be touched or deleted!)
                MakeVideo(108, "BV1test000008", "周末探店美食Vlog", cover: "mock://art/c", desc: "好吃极了"),
                // 9. Favorite folder direct-ID video (to verify favorite cleanup & history!)
                MakeVideo(109, "BV1test000009", "【壁纸分享】收藏夹今汐", cover: "mock://art/a", desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3100000001",
                    sourceKind: BilibiliSourceKind.FavoriteFolder, sourceName: "精选壁纸", mediaId: 778899)
            };

            var biliMock = new MockBilibiliClient(
                watchLater: videos,
                pinnedComments: new() { [101] = "工坊ID：3100000001" },
                coverBytes: new()
                {
                    ["mock://art/a"] = Encoding.UTF8.GetBytes("mock://art/a"),
                    ["mock://art/b"] = Encoding.UTF8.GetBytes("mock://art/b"),
                    ["mock://art/c"] = Encoding.UTF8.GetBytes("mock://art/c"),
                    ["mock://art/ocr-trigger"] = Encoding.UTF8.GetBytes("mock://art/ocr-trigger")
                });

            var wsGateway = new MockHarvestWorkshopGateway(
                searchResponses: new()
                {
                    ["Shorekeeper"] = [itemRenamedEn],
                    ["The Shorekeeper"] = [itemRenamedEn],
                    ["夜雨都市"] = [itemReview2, itemReview1, itemReview3],
                    ["绝美云端壁纸"] = [itemWrong]
                },
                idResponses: new()
                {
                    [itemDirect.Id] = itemDirect,
                    [itemOcr.Id] = itemOcr,
                    [itemOwned.Id] = itemOwned
                },
                decodedImages: new()
                {
                    ["mock://art/a"] = new(artA, w, h),
                    ["mock://art/b"] = new(artB, w, h),
                    ["mock://art/c"] = new(artC, w, h),
                    ["mock://art/b-noisy"] = new(artBNoisy, w, h),
                    ["mock://art/ocr-trigger"] = new(artOcrTrigger, w, h)
                },
                installedIds: [itemOwned.Id]);

            Task<string?> MockCoverOcr(DecodedImageBuffer img, CancellationToken _)
            {
                // Return printed Workshop ID ONLY for video 103's distinct cover buffer
                return Task.FromResult<string?>(ReferenceEquals(img.BgraPixels, artOcrTrigger) ? "壁纸ID: 3100000003" : null);
            }

            var historyStore = new BilibiliHarvestHistoryStore(tempDir.FullName);
            var coordinator = new BilibiliHarvestCoordinator(biliMock, wsGateway, rules, MockCoverOcr, historyStore);

            // Run Dry-Run Analysis Mode
            var summary = await coordinator.ScanWatchLaterAsync(
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: true),
                progress: null,
                onItemUpdated: null,
                CancellationToken.None);

            check(summary.IsDryRun
                && summary.TotalScanned == 9
                && summary.IgnoredNonWallpaperCount == 1
                && summary.WallpaperVideosFound == 8,
                $"Dry-run summary counts total/wallpaper/ignored accurately (total={summary.TotalScanned}, wp={summary.WallpaperVideosFound}, ignored={summary.IgnoredNonWallpaperCount})");

            var r1 = coordinator.Items.Single(x => x.Video.Aid == 101);
            var r2 = coordinator.Items.Single(x => x.Video.Aid == 102);
            var r3 = coordinator.Items.Single(x => x.Video.Aid == 103);
            var r4 = coordinator.Items.Single(x => x.Video.Aid == 104);
            var r5 = coordinator.Items.Single(x => x.Video.Aid == 105);
            var r6 = coordinator.Items.Single(x => x.Video.Aid == 106);
            var r7 = coordinator.Items.Single(x => x.Video.Aid == 107);
            var r8 = coordinator.Items.Single(x => x.Video.Aid == 108);
            var r9 = coordinator.Items.Single(x => x.Video.Aid == 109);

            check(r1.Bucket == BilibiliHarvestBucket.HighConfidence && r1.MatchedTier == BilibiliMatchTier.Tier1DirectId && r1.ShouldSubscribe && r1.ShouldCleanup,
                "Tier 1 pinned-comment direct ID reaches HighConfidence and pre-checks subscribe & cleanup");
            check(r2.Bucket == BilibiliHarvestBucket.HighConfidence && r2.MatchedTier == BilibiliMatchTier.Tier3AliasRecall
                && r2.SelectedWorkshopIds.SequenceEqual([itemRenamedEn.Id]),
                "Tier 3 cross-language alias recall matches renamed English Workshop upload with HighConfidence");
            check(r3.Bucket == BilibiliHarvestBucket.HighConfidence && r3.MatchedTier == BilibiliMatchTier.Tier4CoverOcr
                && r3.SelectedWorkshopIds.SequenceEqual([itemOcr.Id]),
                "Tier 4 Cover OCR fallback extracts printed Workshop ID and promotes to HighConfidence");
            check(r4.Bucket == BilibiliHarvestBucket.AlreadyOwned && !r4.ShouldSubscribe && r4.ShouldCleanup && r4.CleanupIntent == CleanupIntent.ExplicitRemoval,
                "AlreadyOwned wallpaper is never re-subscribed and defaults to cleanup when AutoCleanupOnSelect is enabled");
            check(r5.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly && !r5.ShouldSubscribe && r5.ShouldCleanup && r5.CleanupIntent == CleanupIntent.ExplicitRemoval
                && r5.FakeShare.CloudLinks.Any(l => l.Contains("pan.quark.cn/s/fake999")),
                "SuspectedFakeCloudOnly captures cloud links, never subscribes wrong wallpaper, and defaults to cleanup when AutoCleanupOnSelect is enabled");
            check(r6.Bucket == BilibiliHarvestBucket.NeedsReview && !r6.ShouldSubscribe && !r6.ShouldCleanup && r6.Candidates.Count == 3,
                $"NeedsReview video stays unchecked with top-3 switchable candidates (bucket={r6.Bucket}, topVis={r6.Candidates.FirstOrDefault()?.VisualScore:F2}, cands={r6.Candidates.Count})");

            // Verify exact bucket threshold boundaries (0.78 High, 0.55..0.77 NeedsReview, <0.55 Unmatched)
            var noFake = new BilibiliFakeShareAssessment(false, [], [], null);
            check(BilibiliHarvestMatcher.ClassifyHarvestBucket(BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake, [MakeRanked(1UL, "T", 0.78f)], _ => false) == BilibiliHarvestBucket.HighConfidence
                && BilibiliHarvestMatcher.ClassifyHarvestBucket(BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake, [MakeRanked(1UL, "T", 0.77f)], _ => false) == BilibiliHarvestBucket.NeedsReview
                && BilibiliHarvestMatcher.ClassifyHarvestBucket(BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake, [MakeRanked(1UL, "T", 0.55f)], _ => false) == BilibiliHarvestBucket.NeedsReview
                && BilibiliHarvestMatcher.ClassifyHarvestBucket(BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake, [MakeRanked(1UL, "T", 0.54f)], _ => false) == BilibiliHarvestBucket.Unmatched,
                "Bucket assignment enforces exact visual thresholds (High>=0.78, NeedsReview 0.55..0.77, Unmatched<0.55)");
            check(r7.Bucket == BilibiliHarvestBucket.SuspectedCompilation && !r7.ShouldSubscribe && r7.ShouldCleanup && r7.CleanupIntent == CleanupIntent.ExplicitRemoval,
                "Empty SuspectedCompilation (no parsed items/candidates) leaves subscribe unchecked and defaults to cleanup when AutoCleanupOnSelect is enabled");
            check(r8.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper && !r8.ShouldSubscribe && !r8.ShouldCleanup,
                "IgnoredNonWallpaper is never selected for subscribe or cleanup");

            // Attempt to force cleanup on IgnoredNonWallpaper must be rejected!
            coordinator.SetItemCleanup(r8, true);
            coordinator.SetCleanupForBucket(BilibiliHarvestBucket.IgnoredNonWallpaper, true);
            check(!r8.ShouldCleanup, "IgnoredNonWallpaper can NEVER be marked for cleanup");

            // Dry-Run ExecuteConfirmedActionsAsync MUST guarantee ZERO mutations!
            string dryReportJson = coordinator.ExportAnalysisReportJson(isDryRunOverride: true);
            check(dryReportJson.Contains("wallarchivist-bilibili-analysis-report-v1")
                && dryReportJson.Contains("SuspectedFakeCloudOnly")
                && dryReportJson.Contains("pan.quark.cn/s/fake999"),
                "ExportAnalysisReportJson exports complete dry-run accuracy breakdown JSON");

            var dryExec = await coordinator.ExecuteConfirmedActionsAsync(
                new BilibiliExecutionOptions(IsDryRun: true), progress: null, CancellationToken.None);
            check(dryExec.WasDryRun
                && wsGateway.SubscribeCallCount == 0
                && biliMock.RemovedWatchLaterAids.Count == 0
                && biliMock.RemovedFavoritePairs.Count == 0
                && historyStore.LoadEntries().Count == 0,
                "Dry-Run execution guarantees ZERO Steam subscribe calls, ZERO Bilibili deletes, and ZERO history writes");

            // Real confirmed execution: also enable cleaning AlreadyOwned (r4) and FakeCloudOnly (r5) explicitly
            coordinator.SetCleanupForBucket(BilibiliHarvestBucket.AlreadyOwned, true);
            coordinator.SetCleanupForBucket(BilibiliHarvestBucket.SuspectedFakeCloudOnly, true);

            var liveExec = await coordinator.ExecuteConfirmedActionsAsync(
                new BilibiliExecutionOptions(
                    IsDryRun: false,
                    AllowCleanupWatchLater: true,
                    AllowCleanupFavorites: true,
                    AllowCleanupSuspectedFakeCloudOnly: true,
                    AllowCleanupAlreadyOwned: true),
                progress: null,
                CancellationToken.None);

            // r1 & r9 both map to 3100000001 -> must deduplicate to 3 unique IDs: 3100000001, 3100000002, 3100000003!
            check(!liveExec.WasDryRun
                && wsGateway.SubscribeCallCount == 1
                && wsGateway.LastSubscribedIds.OrderBy(x => x).SequenceEqual([3100000001UL, 3100000002UL, 3100000003UL]),
                $"Confirmed execution deduplicates Steam subscriptions across Watch Later & Favorites (got: {string.Join(",", wsGateway.LastSubscribedIds)})");

            // Watch Later cleaned: 101, 102, 103, 104 (AlreadyOwned), 105 (FakeCloudOnly), 107 (empty SuspectedCompilation). Never 106/108!
            check(liveExec.CleanedWatchLaterCount == 6
                && biliMock.RemovedWatchLaterAids.OrderBy(x => x).SequenceEqual([101L, 102L, 103L, 104L, 105L, 107L])
                && !biliMock.RemovedWatchLaterAids.Contains(106L)
                && !biliMock.RemovedWatchLaterAids.Contains(108L),
                "Watch Later cleanup removes ONLY confirmed items and NEVER touches NeedsReview or non-wallpaper videos");

            // Favorite cleaned: (109, 778899)
            check(liveExec.CleanedFavoriteCount == 1
                && biliMock.RemovedFavoritePairs.SequenceEqual([(109L, 778899L)]),
                "Favorite folder cleanup sends exact (aid, mediaId) pair");

            // History store atomic round-trip
            var history = historyStore.LoadEntries();
            check(history.Count == 7
                && history.Any(h => h.Bvid == "BV1test000001" && h.VideoUrl == "https://www.bilibili.com/video/BV1test000001" && h.SubscribedWorkshopIds.Contains(3100000001UL))
                && history.Any(h => h.Bvid == "BV1test000009" && h.FavoriteMediaId == 778899L),
                $"Cleanup history persists all 7 removed videos atomically to bilibili-harvest-history.json (count={history.Count})");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static async Task RunAiBridgeAndHistoryChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-ai-");
        try
        {
            // 1. Export pending videos for AI + prompt generation
            var pending = new[]
            {
                MakeVideo(201, "BV1pend000001", "【动态壁纸】未知名称壁纸", cover: "https://i0.hdslb.com/bfs/archive/p1.jpg", desc: "详情见置顶")
            };
            string exportedJson = BilibiliAiBridge.ExportPendingForAiJson(pending);
            check(exportedJson.Contains(BilibiliAiBridge.PendingExportFormat) && exportedJson.Contains("BV1pend000001"),
                "ExportPendingForAiJson produces valid pending JSON with bvid and format header");

            string prompt = BilibiliAiBridge.GenerateAiAgentPrompt(@"C:\temp\pending.json");
            check(prompt.Contains(BilibiliAiBridge.HarvestImportFormat)
                && prompt.Contains(@"C:\temp\pending.json")
                && prompt.Contains("pan.quark.cn")
                && prompt.Contains("isFakeShare"),
                "GenerateAiAgentPrompt includes strict JSON schema, export path, and fake-share detection instructions");

            // 2. ImportAiHarvestJson: fenced JSON + duplicate BV dedup + unsafe URL stripping + invalid row skip
            string aiMarkdownReply = """
            好的，我已整理好结果：
            ```json
            {
              "format": "wallarchivist-bilibili-harvest-v1",
              "version": 1,
              "entries": [
                {
                  "bvid": "BV1ai0000001",
                  "aid": 301,
                  "title": "【4K动态壁纸】流萤\u202E星穹",
                  "coverUrl": "https://i0.hdslb.com/bfs/archive/ai1.jpg",
                  "workshopIds": [3262683806, 431960],
                  "candidateTitles": ["流萤"],
                  "isFakeShare": false,
                  "cloudLinks": [],
                  "sourceType": "WatchLater",
                  "mediaId": null
                },
                {
                  "bvid": "BV1ai0000001",
                  "aid": 301,
                  "title": "重复项合并",
                  "coverUrl": "file:///C:/Windows/win.ini",
                  "workshopIds": ["3262683807"],
                  "candidateTitles": ["Firefly"],
                  "isFakeShare": false,
                  "cloudLinks": ["file:///evil", "https://pan.quark.cn/s/ok123"],
                  "sourceType": "WatchLater"
                },
                {
                  "bvid": "BV1aiFake001",
                  "aid": 302,
                  "title": "【动态壁纸】网盘自取",
                  "coverUrl": "https://i0.hdslb.com/bfs/archive/ai2.jpg",
                  "workshopIds": [],
                  "candidateTitles": [],
                  "isFakeShare": true,
                  "cloudLinks": ["https://pan.quark.cn/s/fakeonly"],
                  "sourceType": "FavoriteFolder",
                  "mediaId": 990011
                },
                {
                  "bvid": "not-a-valid-bv",
                  "aid": 0,
                  "title": "无效记录"
                }
              ]
            }
            ```
            """;

            var imported = BilibiliAiBridge.ImportAiHarvestJson(aiMarkdownReply);
            check(imported.Entries.Count == 2
                && imported.DuplicateCount == 1
                && imported.SkippedInvalidCount == 1,
                $"ImportAiHarvestJson parses markdown-fenced JSON, merges duplicate BV, and skips invalid entries (entries={imported.Entries.Count}, dup={imported.DuplicateCount}, invalid={imported.SkippedInvalidCount})");

            var first = imported.Entries[0];
            check(first.WorkshopIds.SequenceEqual([3262683806UL, 3262683807UL])
                && !first.Title.Contains('\u202E')
                && first.CandidateTitles.SequenceEqual(["流萤", "Firefly"])
                && first.CloudLinks.SequenceEqual(["https://pan.quark.cn/s/ok123"]),
                "ImportAiHarvestJson filters appId 431960, strips BiDi overrides & file:// URLs, and merges duplicate BV data");

            // Malformed JSON must throw InvalidDataException
            bool rejectedMalformed = false;
            try { _ = BilibiliAiBridge.ImportAiHarvestJson("{ broken json "); }
            catch (InvalidDataException) { rejectedMalformed = true; }
            check(rejectedMalformed, "ImportAiHarvestJson rejects malformed JSON cleanly with InvalidDataException");

            // Feed AI JSON directly into BilibiliHarvestCoordinator verification pipeline
            var biliMock = new MockBilibiliClient([], new(), new());
            var wsGateway = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new()
                {
                    [3262683806UL] = MakeWorkshopItem(3262683806UL, "流萤 1", ""),
                    [3262683807UL] = MakeWorkshopItem(3262683807UL, "流萤 2", "")
                },
                decodedImages: new(),
                installedIds: []);
            var historyStore = new BilibiliHarvestHistoryStore(tempDir.FullName);
            var coord = new BilibiliHarvestCoordinator(biliMock, wsGateway, null, null, historyStore);
            var (_, aiSummary) = await coord.ImportAiHarvestJsonAsync(
                aiMarkdownReply,
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false),
                progress: null,
                onItemUpdated: null,
                CancellationToken.None);
            check(aiSummary.HighConfidenceTotalCount == 1 && aiSummary.SuspectedFakeCloudOnlyCount == 1,
                $"AI-imported entries route through identical coordinator verification pipeline (high={aiSummary.HighConfidenceTotalCount}, fake={aiSummary.SuspectedFakeCloudOnlyCount})");

            // History store backup recovery check
            var hStore = new BilibiliHarvestHistoryStore(tempDir.FullName);
            hStore.AppendEntries([
                new BilibiliCleanupHistoryEntry(DateTimeOffset.UtcNow, "BV1hist000001", 901, "https://www.bilibili.com/video/BV1hist000001",
                    "历史记录测试", "稍后再看", BilibiliSourceKind.WatchLater, null, [3262683806UL], "RemoveWatchLater(Subscribed)")
            ]);
            hStore.AppendEntries([
                new BilibiliCleanupHistoryEntry(DateTimeOffset.UtcNow, "BV1hist000002", 902, "https://www.bilibili.com/video/BV1hist000002",
                    "历史记录测试2", "收藏夹", BilibiliSourceKind.FavoriteFolder, 12345, [3262683807UL], "RemoveFavorite(Subscribed)")
            ]);
            var loadedHist = hStore.LoadEntries();
            check(loadedHist.Count == 2 && loadedHist[0].Bvid == "BV1hist000002" && loadedHist[1].Bvid == "BV1hist000001",
                "BilibiliHarvestHistoryStore persists newest-first and round-trips cleanly");

            // Corrupt primary file -> recovers from .previous backup!
            File.WriteAllText(hStore.HistoryFilePath, "{corrupted");
            var recoveredHist = hStore.LoadEntries();
            check(recoveredHist.Count == 1 && recoveredHist[0].Bvid == "BV1hist000001",
                "BilibiliHarvestHistoryStore recovers gracefully from .previous backup if primary file is corrupted");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static BilibiliVideoItem MakeVideo(
        long aid,
        string bvid,
        string title,
        string cover = "",
        string desc = "",
        string? pinned = null,
        BilibiliSourceKind sourceKind = BilibiliSourceKind.WatchLater,
        string sourceName = "稍后再看",
        long? mediaId = null) =>
        new(aid, bvid, title, cover, desc, pinned, [], "", "UP测试", 1001, 30, sourceKind, sourceName, mediaId);

    private static WorkshopRemoteItem MakeWorkshopItem(ulong id, string title, string previewUrl) =>
        new(id, title, "", 12345UL, 1700000000u, 1700000000u, 12_000_000L, 100u, 1u, 0.99f, 5000UL, 1000UL,
            ["Video", "Everyone"], previewUrl, WallpaperContentRating.Everyone, "video", "3840 x 2160",
            null, IsSubscribedOnSteam: false, IsInstalledOnSteam: false);

    private static RankedCandidateResult MakeRanked(ulong id, string title, float visualScore, bool exactId = false) =>
        new(MakeWorkshopItem(id, title, ""), visualScore, 0.5f, visualScore, exactId, false, false, ScreenshotMatchConfidence.Review, "");

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] MakeArtwork(int w, int h, int seed)
    {
        var buf = new byte[w * h * 4];
        int mode = seed % 3;
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)h;
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)w;
                float r, g, b;
                if (mode == 0)
                {
                    float d = MathF.Sqrt((nx - 0.3f) * (nx - 0.3f) + (ny - 0.35f) * (ny - 0.35f));
                    bool ridge = ny > 0.65f + 0.12f * MathF.Sin(nx * 6f);
                    r = ridge ? 38f : Math.Clamp(240f - d * 180f, 45f, 250f);
                    g = ridge ? 26f : Math.Clamp(160f - d * 140f + ny * 35f, 30f, 230f);
                    b = ridge ? 55f : Math.Clamp(75f + nx * 80f, 25f, 185f);
                }
                else if (mode == 1)
                {
                    float d = MathF.Sqrt((nx - 0.72f) * (nx - 0.72f) + (ny - 0.42f) * (ny - 0.42f));
                    bool pillar = nx < 0.28f && ny > 0.25f;
                    r = pillar ? 30f : Math.Clamp(45f + (1f - d) * 145f, 25f, 225f);
                    g = pillar ? 50f : Math.Clamp(120f + (1f - ny) * 95f - d * 40f, 40f, 240f);
                    b = pillar ? 95f : Math.Clamp(185f + nx * 65f, 90f, 252f);
                }
                else
                {
                    float band = MathF.Exp(-MathF.Pow((ny - 0.50f - 0.14f * MathF.Cos(nx * 5f)) * 5.2f, 2f));
                    r = Math.Clamp(45f + nx * 135f + band * 70f, 20f, 245f);
                    g = Math.Clamp(95f + band * 145f, 35f, 250f);
                    b = Math.Clamp(85f + (1f - nx) * 125f, 30f, 235f);
                }
                int o = (y * w + x) * 4;
                buf[o] = (byte)b;
                buf[o + 1] = (byte)g;
                buf[o + 2] = (byte)r;
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] BlendArtwork(byte[] a, byte[] b, float alpha)
    {
        var outBuf = new byte[a.Length];
        for (int i = 0; i < a.Length; i += 4)
        {
            outBuf[i] = (byte)Math.Clamp((int)(a[i] * (1f - alpha) + b[i] * alpha), 0, 255);
            outBuf[i + 1] = (byte)Math.Clamp((int)(a[i + 1] * (1f - alpha) + b[i + 1] * alpha), 0, 255);
            outBuf[i + 2] = (byte)Math.Clamp((int)(a[i + 2] * (1f - alpha) + b[i + 2] * alpha), 0, 255);
            outBuf[i + 3] = 255;
        }
        return outBuf;
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    private sealed class MockBilibiliClient(
        IReadOnlyList<BilibiliVideoItem> watchLater,
        Dictionary<long, string> pinnedComments,
        Dictionary<string, byte[]> coverBytes) : IBilibiliApiClient
    {
        public List<long> RemovedWatchLaterAids { get; } = [];
        public List<(long Aid, long MediaId)> RemovedFavoritePairs { get; } = [];

        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;

        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) =>
            Task.FromResult(new BilibiliQrGenerateResult("mock", "https://bilibili.com", QrCodeEncoder.Encode("https://bilibili.com")));

        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) =>
            Task.FromResult(new BilibiliQrPollResult(BilibiliQrPollState.Success, 0, "ok"));

        public void Logout() { }

        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
            Task.FromResult(new BilibiliAccountInfo(1, "MockUser", "", true));

        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) =>
            Task.FromResult(watchLater);

        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);

        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new BilibiliFavoritePage([], false, 0));

        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct)
        {
            var found = watchLater.FirstOrDefault(v => v.Bvid == bvid);
            if (found is null) return Task.FromResult<BilibiliVideoDetail?>(null);
            return Task.FromResult<BilibiliVideoDetail?>(new BilibiliVideoDetail(
                found.Aid, found.Bvid, found.Title, found.Description, found.CoverUrl,
                found.CategoryName, found.OwnerName, found.OwnerMid, found.DurationSeconds, found.Tags));
        }

        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) =>
            Task.FromResult(pinnedComments.TryGetValue(aid, out var text) ? text : null);

        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
            Task.FromResult(coverBytes.TryGetValue(coverUrl, out var bytes) ? bytes : null);

        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            RemovedWatchLaterAids.Add(aid);
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }

        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct)
        {
            RemovedFavoritePairs.Add((aid, mediaId));
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
    }

    private static async Task RunUnlimitedScanLimitChecks(Action<bool, string> check)
    {
        var defaults = new BilibiliHarvestOptions();
        check(defaults.MaxVideosToScan == 0, "BilibiliHarvestOptions defaults MaxVideosToScan to 0 (unlimited)");

        var allItems = Enumerable.Range(1, 350)
            .Select(i => new BilibiliVideoItem(
                Aid: i,
                Bvid: $"BV1TEST{i:D5}",
                Title: $"日常美食教程 #{i}",
                CoverUrl: "",
                Description: "",
                PinnedComment: null,
                Tags: [],
                CategoryName: "美食",
                OwnerName: "Chef",
                OwnerMid: 1,
                DurationSeconds: 120,
                SourceKind: BilibiliSourceKind.FavoriteFolder,
                SourceName: "LargeFolder",
                FavoriteMediaId: 999))
            .ToArray();

        var client = new PagedMockBilibiliClient(allItems);
        var gateway = new MockHarvestWorkshopGateway([], [], [], []);
        var coordinator = new BilibiliHarvestCoordinator(client, gateway);

        var unlimitedSummary = await coordinator.ScanFavoriteFolderAsync(
            999,
            "LargeFolder",
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false, MaxVideosToScan: 0),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);
        check(unlimitedSummary.TotalScanned == 350,
            $"Unlimited (0) scan reads all 350 items across 18 pages (got {unlimitedSummary.TotalScanned})");

        var customSummary = await coordinator.ScanFavoriteFolderAsync(
            999,
            "LargeFolder",
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false, MaxVideosToScan: 250),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);
        check(customSummary.TotalScanned == 250,
            $"Custom scan limit 250 (>200) scans exactly 250 items (got {customSummary.TotalScanned})");
    }

    private sealed class PagedMockBilibiliClient(IReadOnlyList<BilibiliVideoItem> folderItems) : IBilibiliApiClient
    {
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
            Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct)
        {
            int skip = Math.Max(0, page - 1) * pageSize;
            var slice = folderItems.Skip(skip).Take(pageSize).ToArray();
            bool hasMore = skip + slice.Length < folderItems.Count;
            return Task.FromResult(new BilibiliFavoritePage(slice, hasMore, folderItems.Count));
        }
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) =>
            Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    }

    private sealed class MockHarvestWorkshopGateway(
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResponses,
        Dictionary<ulong, WorkshopRemoteItem> idResponses,
        Dictionary<string, DecodedImageBuffer> decodedImages,
        HashSet<ulong> installedIds) : IWorkshopSearchGateway
    {
        public int SubscribeCallCount { get; private set; }
        public ulong[] LastSubscribedIds { get; private set; } = [];

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            var items = searchResponses.TryGetValue(query, out var list) ? list : [];
            return Task.FromResult(new WorkshopSearchPage(items, (uint)items.Count, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct)
        {
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids.Distinct())
            {
                if (idResponses.TryGetValue(id, out var item)) found.Add(item);
                else missing.Add(id);
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(decodedImages.ContainsKey(previewUrl) ? Encoding.UTF8.GetBytes(previewUrl) : null);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct)
        {
            string key = Encoding.UTF8.GetString(encodedBytes);
            return Task.FromResult(decodedImages.TryGetValue(key, out var img) ? img : null);
        }

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            bool triggerDownload, IProgress<int>? progress, CancellationToken ct)
        {
            SubscribeCallCount++;
            LastSubscribedIds = ids.ToArray();
            var ok = ids.ToHashSet();
            return Task.FromResult(new WorkshopSubscribeResult(ok, new HashSet<ulong>(), ok, new HashSet<ulong>(), new HashSet<ulong>()));
        }

        public bool IsLocallyInstalled(ulong workshopId) => installedIds.Contains(workshopId);
        public string? GetCachedAuthorName(ulong ownerSteamId) => $"Author-{ownerSteamId}";
    }

    private static async Task RunTask14TimeoutAndRealDataRegressionChecks(Action<bool, string> check)
    {
        // 1. Simulated TaskCanceledException (HttpClient.Timeout where caller ct.IsCancellationRequested == false)
        // on video #2 out of 10 MUST NOT abort videos #3..#10!
        var tenVideos = Enumerable.Range(1, 10)
            .Select(i => MakeVideo(
                aid: 5000 + i,
                bvid: $"BV1TMOUT{i:D4}",
                title: $"【4K动态壁纸】壁纸测试 #{i}",
                cover: $"mock://t/{i}",
                desc: i == 2 ? "Wallpaper Engine 慢请求测试" : $"Wallpaper Engine 工坊ID：{3200000000UL + (ulong)i}"))
            .ToArray();

        var timeoutBili = new FaultInjectingBilibiliClient(
            tenVideos,
            timeoutOnDetailBvid: "BV1TMOUT0002",
            timeoutOnPinnedAid: 5002,
            timeoutOnCoverUrl: "mock://t/2");

        var idMap = Enumerable.Range(1, 10)
            .ToDictionary(i => 3200000000UL + (ulong)i, i => MakeWorkshopItem(3200000000UL + (ulong)i, $"WS #{i}", ""));
        var timeoutGateway = new FaultInjectingWorkshopGateway(idMap, timeoutOnSearchQuery: "壁纸测试 #2");
        var timeoutCoord = new BilibiliHarvestCoordinator(timeoutBili, timeoutGateway);

        var progressUpdates = new List<(int Completed, int Total)>();
        var timeoutSummary = await timeoutCoord.ScanWatchLaterAsync(
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: _ => progressUpdates.Add((timeoutCoord.CurrentScanCompleted, timeoutCoord.CurrentScanTotal)),
            CancellationToken.None);

        check(timeoutSummary.TotalScanned == 10
            && timeoutCoord.Items.Count == 10
            && timeoutSummary.HighConfidenceTotalCount == 9
            && progressUpdates.Count == 10
            && progressUpdates[^1] == (10, 10),
            $"HTTP timeout (TaskCanceledException with non-canceled caller CT) on video #2 never aborts videos #3..#10 (scanned={timeoutSummary.TotalScanned}, high={timeoutSummary.HighConfidenceTotalCount})");

        // Verify bounded per-step linked timeout CTS cuts off a hung call cleanly without aborting remaining videos
        var hungVideos = new[]
        {
            MakeVideo(5101, "BV1HUNG0001", "【4K动态壁纸】慢接口视频", desc: "Wallpaper Engine"),
            MakeVideo(5102, "BV1HUNG0002", "【4K动态壁纸】正常视频", desc: "Wallpaper Engine 工坊ID：3200000001")
        };
        var hungBili = new FaultInjectingBilibiliClient(hungVideos, hangOnDetailBvid: "BV1HUNG0001");
        var hungCoord = new BilibiliHarvestCoordinator(hungBili, timeoutGateway)
        {
            NetworkStepTimeout = TimeSpan.FromMilliseconds(100)
        };
        var hungSummary = await hungCoord.ScanWatchLaterAsync(
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);
        check(hungSummary.TotalScanned == 2
            && hungSummary.HighConfidenceTotalCount == 1
            && hungCoord.Items[0].StatusNote.Contains("超时", StringComparison.Ordinal),
            $"Bounded linked per-step timeout cuts off hung detail call, records timeout note, and finishes remaining videos (scanned={hungSummary.TotalScanned}, note='{hungCoord.Items[0].StatusNote}')");

        // Also verify BilibiliApiClient degrades TaskCanceledException (HttpClient.Timeout) cleanly to null when caller ct is not canceled
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-timeout-");
        try
        {
            using var timeoutHandler = new FakeHttpHandler(_ => throw new TaskCanceledException("Simulated HttpClient.Timeout"));
            using var apiClient = new BilibiliApiClient(tempDir.FullName, timeoutHandler, minRequestInterval: TimeSpan.Zero);
            string? pinnedTimeout = await apiClient.GetPinnedCommentTextAsync(5002, CancellationToken.None);
            byte[]? coverTimeout = await apiClient.DownloadCoverBytesAsync("https://i0.hdslb.com/bfs/archive/slow.jpg", CancellationToken.None);
            check(pinnedTimeout is null && coverTimeout is null,
                "BilibiliApiClient treats HttpClient.Timeout TaskCanceledException as graceful null degradation when caller CT is not canceled");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }

        // 2. Real caller ct.Cancel() DOES stop cleanly!
        using var cancelCts = new CancellationTokenSource();
        var cancelCoord = new BilibiliHarvestCoordinator(timeoutBili, timeoutGateway);
        bool cancelledCleanly = false;
        try
        {
            await cancelCoord.ScanWatchLaterAsync(
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
                progress: null,
                onItemUpdated: _ =>
                {
                    if (cancelCoord.CurrentScanCompleted >= 3)
                        cancelCts.Cancel();
                },
                cancelCts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelledCleanly = cancelCts.IsCancellationRequested;
        }
        check(cancelledCleanly && cancelCoord.Items.Count == 3,
            $"Real caller ct.Cancel() stops scan cleanly at video #3 (cancelled={cancelledCleanly}, count={cancelCoord.Items.Count})");

        // 3. pan.xunlei.com & 夸夸 detected cleanly as cloud-only
        var xunleiVideo = MakeVideo(6001, "BV1ooyZzsEQG", "【4K动态壁纸】绝美云海壁纸",
            desc: "迅雷云盘自取：https://pan.xunlei.com/s/VON9test123456?pwd=abcd#");
        var xunleiFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(xunleiVideo);
        var xunleiBucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliHarvestMatcher.ClassifyVideoSource(xunleiVideo),
            directResolvedItems: [],
            xunleiFake,
            rankedCandidates: [],
            isAlreadyOwned: _ => false);
        check(xunleiFake.HasCloudBait
            && xunleiFake.CloudLinks.Any(l => l.Contains("pan.xunlei.com/s/VON9test123456", StringComparison.OrdinalIgnoreCase))
            && xunleiBucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly,
            "pan.xunlei.com (迅雷云盘) is detected cleanly as SuspectedFakeCloudOnly");

        var kuakuaVideo = MakeVideo(6002, "BV1kuakua0001", "【4K动态壁纸】星穹少女",
            desc: "动态壁纸分享，夸夸自取见置顶",
            pinned: "夸夸：见简介无提取码");
        var kuakuaFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(kuakuaVideo);
        var kuakuaBucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliHarvestMatcher.ClassifyVideoSource(kuakuaVideo),
            directResolvedItems: [],
            kuakuaFake,
            rankedCandidates: [],
            isAlreadyOwned: _ => false);
        check(kuakuaFake.HasCloudBait
            && kuakuaFake.MatchedKeywords.Any(k => k.Contains("夸夸", StringComparison.Ordinal))
            && kuakuaBucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly,
            "Bilibili UP-evasion alias '夸夸' is detected cleanly as SuspectedFakeCloudOnly");

        // 4. Pixiv IDs (原画p站坐标：作品id：148521465, pid, pixiv, 画师, 插画id) are strictly excluded from Workshop IDs
        var pixivVideo = MakeVideo(6003, "BV17wySzcEEt", "【4K动态壁纸】夕阳海岸",
            desc: "动态壁纸分享\n原画p站坐标：作品id：148521465\n画师id：987654321\npid: 148521466\n插画id：148521467\nhttps://www.pixiv.net/artworks/148521468");
        var pixivIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(pixivVideo);
        check(!pixivIds.HasExplicitId && pixivIds.AllIds.Length == 0,
            $"Pixiv artwork/artist IDs (原画p站坐标：作品id：148521465) are NEVER extracted as Steam Workshop IDs (got: {string.Join(",", pixivIds.AllIds)})");

        var pixivPlusWorkshop = MakeVideo(6004, "BV17wySzcEE2", "【4K动态壁纸】夕阳海岸",
            desc: "原画p站坐标：作品id：148521465\n工坊ID：3262683806");
        var mixedIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(pixivPlusWorkshop);
        check(mixedIds.HasExplicitId && mixedIds.ExplicitIds.SequenceEqual([3262683806UL]),
            $"Pixiv exclusion preserves genuine Steam Workshop ID on next line (got: {string.Join(",", mixedIds.ExplicitIds)})");

        // 5. Non-WE Steam mod (僵毁模组 + non-431960 consumer_app_id = 108600) is rejected / ignored cleanly
        var zomboidModVideo = MakeVideo(6005, "BV1A4sY6cEUe", "僵毁模组推荐：超实用生存背包 Mod",
            desc: "Steam创意工坊订阅：https://steamcommunity.com/sharedfiles/filedetails/?id=3842318650");
        check(BilibiliHarvestMatcher.ClassifyVideoSource(zomboidModVideo) == BilibiliVideoClassification.IgnoredNonWallpaper,
            "Project Zomboid mod video (僵毁模组 + Steam Workshop URL without wallpaper keywords) classifies as IgnoredNonWallpaper");

        // Even without mod keywords in title, a Steam Workshop URL whose item has consumer_app_id != 431960 (108600) must be rejected & ignored!
        var stealthModVideo = MakeVideo(6006, "BV1A4sY6cEU2", "生存背包分享",
            desc: "链接：https://steamcommunity.com/sharedfiles/filedetails/?id=3842318650");
        var zomboidRemoteItem = MakeWorkshopItem(3842318650UL, "Survival Backpack", "") with { ConsumerAppId = 108600u };
        var modGateway = new FaultInjectingWorkshopGateway(new Dictionary<ulong, WorkshopRemoteItem> { [3842318650UL] = zomboidRemoteItem });
        var modBili = new FaultInjectingBilibiliClient([stealthModVideo]);
        var modCoord = new BilibiliHarvestCoordinator(modBili, modGateway);
        var modSummary = await modCoord.ScanWatchLaterAsync(
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);
        var modResult = modCoord.Items.Single();
        check(modSummary.IgnoredNonWallpaperCount == 1
            && modResult.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper
            && !modResult.ShouldSubscribe
            && modResult.Candidates.Count == 0,
            $"Non-431960 Steam Workshop item (consumer_app_id=108600) is rejected and ignored cleanly (bucket={modResult.Bucket})");

        // 6. Real Watch Later AI-wallpaper title cleaning tests
        var t1 = BilibiliTitleCleaner.Clean("[4k 120帧 动态壁纸] 天气越来越冷了呢 -- 安和昂");
        check(t1.CleanedQuery.Contains("天气越来越冷了呢")
            && t1.CleanedQuery.Contains("安和昂")
            && !t1.CleanedQuery.Contains("120帧")
            && !t1.CleanedQuery.Contains("动态壁纸"),
            $"Title clean 1 strips '[4k 120帧 动态壁纸]' and keeps artwork+character (got '{t1.CleanedQuery}')");

        var t2 = BilibiliTitleCleaner.Clean("群星龙王·双生|ChatGPT动态壁纸(Codex+WallpaperEngine)【4K / 192kHz Hi-Res】");
        check(t2.CleanedQuery == "群星龙王·双生",
            $"Title clean 2 strips ChatGPT/(Codex+WallpaperEngine)/192kHz Hi-Res and keeps '群星龙王·双生' (got '{t2.CleanedQuery}')");

        var t3 = BilibiliTitleCleaner.Clean("【Krea2】洁尔佩塔-触摸夕阳 动态壁纸");
        check(t3.CleanedQuery == "洁尔佩塔-触摸夕阳",
            $"Title clean 3 strips '【Krea2】' and '动态壁纸' and keeps '洁尔佩塔-触摸夕阳' (got '{t3.CleanedQuery}')");

        var t4 = BilibiliTitleCleaner.Clean("[krea2_动态壁纸]WHITEFIELD ASCENT");
        check(t4.CleanedQuery == "WHITEFIELD ASCENT",
            $"Title clean 4 strips '[krea2_动态壁纸]' and keeps 'WHITEFIELD ASCENT' (got '{t4.CleanedQuery}')");
    }

    private sealed class FaultInjectingBilibiliClient(
        IReadOnlyList<BilibiliVideoItem> watchLater,
        string? timeoutOnDetailBvid = null,
        long? timeoutOnPinnedAid = null,
        string? timeoutOnCoverUrl = null,
        string? hangOnDetailBvid = null) : IBilibiliApiClient
    {
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
            Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) =>
            Task.FromResult(watchLater);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new BilibiliFavoritePage([], false, 0));

        public async Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct)
        {
            if (bvid == hangOnDetailBvid)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return null;
            }
            if (bvid == timeoutOnDetailBvid)
                throw new TaskCanceledException("Simulated HttpClient.Timeout on video detail");
            var v = watchLater.FirstOrDefault(x => x.Bvid == bvid);
            return v is null
                ? null
                : new BilibiliVideoDetail(v.Aid, v.Bvid, v.Title, v.Description, v.CoverUrl, v.CategoryName, v.OwnerName, v.OwnerMid, v.DurationSeconds, v.Tags);
        }

        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct)
        {
            if (aid == timeoutOnPinnedAid)
                throw new TaskCanceledException("Simulated HttpClient.Timeout on pinned comment");
            return Task.FromResult<string?>(null);
        }

        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct)
        {
            if (coverUrl == timeoutOnCoverUrl)
                throw new TaskCanceledException("Simulated HttpClient.Timeout on cover download");
            return Task.FromResult<byte[]?>(null);
        }

        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    }

    private sealed class FaultInjectingWorkshopGateway(
        Dictionary<ulong, WorkshopRemoteItem> idResponses,
        string? timeoutOnSearchQuery = null) : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            if (timeoutOnSearchQuery is not null && query.Contains(timeoutOnSearchQuery, StringComparison.OrdinalIgnoreCase))
                throw new TaskCanceledException("Simulated HttpClient.Timeout on Steam search");
            return Task.FromResult(new WorkshopSearchPage([], 0, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct)
        {
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids.Distinct())
            {
                if (idResponses.TryGetValue(id, out var item)) found.Add(item);
                else missing.Add(id);
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private static async Task RunTask17SpeedConcurrencyAndPipelineOrderChecks(Action<bool, string> check)
    {
        const int w = 256, h = 144;
        byte[] artA = MakeArtwork(w, h, seed: 11);
        byte[] artC = MakeArtwork(w, h, seed: 33);

        // 1. Instant Non-Wallpaper Pre-Pass (< 5 ms, 0 network calls) + Stage 0 Batch Tier-1 Direct IDs
        var mixedVideos = new List<BilibiliVideoItem>(208);
        var batchIdMap = new Dictionary<ulong, WorkshopRemoteItem>();
        for (int i = 1; i <= 200; i++)
        {
            mixedVideos.Add(MakeVideo(7000 + i, $"BV1NONWP{i:D4}", $"周末日常美食 Vlog #{i}", cover: $"mock://nonwp/{i}", desc: "普通生活记录"));
        }
        for (int i = 1; i <= 8; i++)
        {
            ulong wsId = 3400000000UL + (ulong)i;
            batchIdMap[wsId] = MakeWorkshopItem(wsId, $"Direct WP #{i}", $"mock://ws/{i}");
            mixedVideos.Add(MakeVideo(
                7500 + i,
                $"BV1DIRWP{i:D4}",
                $"【4K动态壁纸】直出工坊壁纸 #{i}",
                cover: $"mock://dir/{i}",
                desc: $"Wallpaper Engine 链接 https://steamcommunity.com/sharedfiles/filedetails/?id={wsId}"));
        }

        var prepassBili = new InstrumentedBilibiliClient(mixedVideos, [], []);
        var prepassGw = new InstrumentedWorkshopGateway([], batchIdMap, []);
        using var prepassCoord = new BilibiliHarvestCoordinator(prepassBili, prepassGw);
        var progressMessages = new List<string>();
        var syncProgress = new SyncProgress<string>(msg =>
        {
            lock (progressMessages) progressMessages.Add(msg);
        });

        var prepassSummary = await prepassCoord.AnalyzeVideosAsync(
            mixedVideos,
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: true),
            syncProgress,
            onItemUpdated: null,
            CancellationToken.None);

        check(prepassSummary.TotalScanned == 208
            && prepassSummary.IgnoredNonWallpaperCount == 200
            && prepassSummary.WallpaperVideosFound == 8
            && prepassSummary.HighConfidenceTotalCount == 8
            && prepassCoord.CurrentIgnoredCount == 200
            && prepassCoord.CurrentWallpaperTotal == 8
            && prepassCoord.CurrentWallpaperCompleted == 8
            && prepassBili.DetailCallCount == 0
            && prepassBili.PinnedCallCount == 0
            && prepassBili.CoverDownloadCount == 0
            && prepassGw.SearchCallCount == 0
            && prepassGw.QueryByIdsCallCount == 1
            && progressMessages.Any(m => m.Contains("已跳过 200 条普通视频，正在匹配 8 条壁纸视频 (0/8)", StringComparison.Ordinal)),
            $"Pre-pass skips 200 non-wallpapers with 0 network calls, batch-resolves 8 direct IDs in 1 call with 0 cover downloads (detail={prepassBili.DetailCallCount}, pinned={prepassBili.PinnedCallCount}, cover={prepassBili.CoverDownloadCount}, idCalls={prepassGw.QueryByIdsCallCount})");

        check(prepassCoord.Items.Select(x => x.Video.Aid).SequenceEqual(mixedVideos.Select(v => v.Aid)),
            "Pre-pass + batch Stage 0 preserves exact deterministic input ordering across all 208 videos");

        // 2. Stage 1 Steam Title Search FIRST -> Early-exit on high-confidence hit (0 Bilibili detail/pinned calls!)
        // AND Cloud-Link Video WITH matching Steam Wallpaper IS matched cleanly (never falsely dropped!)
        var stage1Videos = new[]
        {
            MakeVideo(8001, "BV1STG1A0001", "【4K动态壁纸】星海灯塔", cover: "mock://art/a", desc: "Wallpaper Engine"),
            MakeVideo(8002, "BV1STG1B0002", "【4K动态壁纸】云海星辰", cover: "mock://art/a", desc: "夸克网盘自取：https://pan.quark.cn/s/cloudwp888")
        };
        var wsStar = MakeWorkshopItem(3500000001UL, "星海灯塔 4K", "mock://art/a");
        var wsCloudReal = MakeWorkshopItem(3500000002UL, "云海星辰 4K", "mock://art/a");
        var stage1Bili = new InstrumentedBilibiliClient(
            stage1Videos,
            pinnedComments: new() { [8001] = "不应该被拉取", [8002] = "不应该被拉取" },
            coverBytes: new() { ["mock://art/a"] = Encoding.UTF8.GetBytes("mock://art/a") });
        var stage1Gw = new InstrumentedWorkshopGateway(
            searchResponses: new()
            {
                ["星海灯塔"] = [wsStar],
                ["云海星辰"] = [wsCloudReal]
            },
            idResponses: new(),
            decodedImages: new() { ["mock://art/a"] = new(artA, w, h) });
        using var stage1Coord = new BilibiliHarvestCoordinator(stage1Bili, stage1Gw);

        var stage1Summary = await stage1Coord.AnalyzeVideosAsync(
            stage1Videos,
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: true),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);

        check(stage1Summary.HighConfidenceTotalCount == 2
            && stage1Coord.Items[0].Bucket == BilibiliHarvestBucket.HighConfidence
            && stage1Coord.Items[1].Bucket == BilibiliHarvestBucket.HighConfidence
            && stage1Coord.Items[1].SelectedWorkshopIds.SequenceEqual([wsCloudReal.Id])
            && stage1Bili.DetailCallCount == 0
            && stage1Bili.PinnedCallCount == 0
            && stage1Gw.SearchCallCount == 2,
            $"Stage 1 Steam title search matches both normal and cloud-link videos with 0 Bilibili detail/pinned calls (high={stage1Summary.HighConfidenceTotalCount}, detail={stage1Bili.DetailCallCount}, pinned={stage1Bili.PinnedCallCount})");

        // 3. Ordering verification: Steam Title Search runs BEFORE Bilibili Detail/Pinned on Steam Misses!
        //    - Video 8101 (FavoriteFolder, empty intro, Steam title miss, pinned comment has Workshop ID) -> Steam search -> Detail -> Pinned -> Resolved!
        //    - Video 8102 (WatchLater, Quark link, Steam search misses, pinned null) -> Steam search -> Pinned (detail skipped!) -> SuspectedFakeCloudOnly, OCR skipped!
        var callTrace = new List<string>();
        int ocrCalls = 0;
        var stage2Videos = new[]
        {
            MakeVideo(8101, "BV1ORD000001", "【4K动态壁纸】未知冷门标题", cover: "mock://art/a", desc: "",
                sourceKind: BilibiliSourceKind.FavoriteFolder, sourceName: "壁纸收藏", mediaId: 12345),
            MakeVideo(8102, "BV1ORD000002", "【4K动态壁纸】仅网盘无工坊作品", cover: "mock://art/a",
                desc: "夸克网盘免费领：https://pan.quark.cn/s/onlycloud999 提取码6666")
        };
        var wsPinnedRecovered = MakeWorkshopItem(3600000099UL, "Recovered By Pinned", "mock://art/a");
        var orderBili = new InstrumentedBilibiliClient(
            stage2Videos,
            pinnedComments: new() { [8101] = "工坊ID：3600000099" },
            coverBytes: new() { ["mock://art/a"] = Encoding.UTF8.GetBytes("mock://art/a") },
            trace: callTrace);
        var orderGw = new InstrumentedWorkshopGateway(
            searchResponses: new() { ["仅网盘无工坊作品"] = [MakeWorkshopItem(3600000008UL, "Unrelated", "mock://art/c")] },
            idResponses: new() { [wsPinnedRecovered.Id] = wsPinnedRecovered },
            decodedImages: new()
            {
                ["mock://art/a"] = new(artA, w, h),
                ["mock://art/c"] = new(artC, w, h)
            },
            trace: callTrace);
        using var orderCoord = new BilibiliHarvestCoordinator(
            orderBili,
            orderGw,
            rules: null,
            coverOcrAsync: (_, _) => { Interlocked.Increment(ref ocrCalls); return Task.FromResult<string?>(null); })
        {
            MaxVideoConcurrency = 1 // Deterministic trace ordering per video
        };

        var orderSummary = await orderCoord.AnalyzeVideosAsync(
            stage2Videos,
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: true),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);

        int idxSearch1 = callTrace.FindIndex(t => t == "search:未知冷门标题");
        int idxDetail1 = callTrace.FindIndex(t => t == "detail:BV1ORD000001");
        int idxPinned1 = callTrace.FindIndex(t => t == "pinned:8101");
        int idxSearch2 = callTrace.FindIndex(t => t == "search:仅网盘无工坊作品");
        int idxDetail2 = callTrace.FindIndex(t => t == "detail:BV1ORD000002");
        int idxPinned2 = callTrace.FindIndex(t => t == "pinned:8102");

        check(orderSummary.HighConfidenceTotalCount == 1
            && orderSummary.SuspectedFakeCloudOnlyCount == 1
            && orderCoord.Items[0].Bucket == BilibiliHarvestBucket.HighConfidence
            && orderCoord.Items[0].MatchedTier == BilibiliMatchTier.Tier1DirectId
            && orderCoord.Items[1].Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
            && idxSearch1 >= 0 && idxDetail1 > idxSearch1 && idxPinned1 > idxDetail1
            && idxSearch2 >= 0 && idxDetail2 == -1 && idxPinned2 > idxSearch2
            && ocrCalls == 0,
            $"Steam search runs strictly before Bilibili detail/pinned; WatchLater cloud-link skips detail & OCR (trace: {string.Join(" -> ", callTrace)}, ocr={ocrCalls})");

        // 4. Concurrent 4-way pipeline speedup + deterministic input ordering + thread-safe counts (16 slow videos x 50ms)
        var slowVideos = Enumerable.Range(1, 16)
            .Select(i => MakeVideo(9000 + i, $"BV1FAST{i:D5}", $"【4K动态壁纸】并发压测壁纸{i:D2}", cover: "mock://art/a", desc: "Wallpaper Engine"))
            .ToArray();
        var slowSearchResponses = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>();
        for (int i = 1; i <= 16; i++)
        {
            slowSearchResponses[$"并发压测壁纸{i:D2}"] = [MakeWorkshopItem(3700000000UL + (ulong)i, $"并发压测壁纸{i:D2}", "mock://art/a")];
        }
        var slowCoverBytes = new Dictionary<string, byte[]> { ["mock://art/a"] = Encoding.UTF8.GetBytes("mock://art/a") };
        var slowDecoded = new Dictionary<string, DecodedImageBuffer> { ["mock://art/a"] = new(artA, w, h) };

        // Baseline: sequential (MaxVideoConcurrency = 1)
        using var seqCoord = new BilibiliHarvestCoordinator(
            new InstrumentedBilibiliClient(slowVideos, [], slowCoverBytes),
            new InstrumentedWorkshopGateway(slowSearchResponses, [], slowDecoded, searchDelayMs: 50))
        {
            MaxVideoConcurrency = 1
        };
        var swSeq = System.Diagnostics.Stopwatch.StartNew();
        var seqSummary = await seqCoord.AnalyzeVideosAsync(
            slowVideos,
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            progress: null, onItemUpdated: null, CancellationToken.None);
        swSeq.Stop();

        // Concurrent: 4-way pipeline (default MaxVideoConcurrency = 4)
        var concBili = new InstrumentedBilibiliClient(slowVideos, [], slowCoverBytes);
        var concGw = new InstrumentedWorkshopGateway(slowSearchResponses, [], slowDecoded, searchDelayMs: 50);
        using var concCoord = new BilibiliHarvestCoordinator(concBili, concGw);
        int callbackCount = 0;
        var swConc = System.Diagnostics.Stopwatch.StartNew();
        var concSummary = await concCoord.AnalyzeVideosAsync(
            slowVideos,
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: _ => callbackCount++,
            CancellationToken.None);
        swConc.Stop();

        double speedup = swSeq.Elapsed.TotalMilliseconds / Math.Max(1.0, swConc.Elapsed.TotalMilliseconds);
        check(seqSummary.HighConfidenceTotalCount == 16
            && concSummary.TotalScanned == 16
            && concSummary.HighConfidenceTotalCount == 16
            && concCoord.CurrentScanCompleted == 16
            && concCoord.CurrentWallpaperCompleted == 16
            && callbackCount == 16
            && concBili.DetailCallCount == 0
            && concBili.PinnedCallCount == 0
            && concCoord.Items.Select(x => x.Video.Aid).SequenceEqual(slowVideos.Select(v => v.Aid))
            && speedup >= 2.2,
            $"4-way concurrent pipeline beats sequential cleanly while preserving exact order & thread-safe counts (seq={swSeq.ElapsedMilliseconds}ms, conc={swConc.ElapsedMilliseconds}ms, speedup={speedup:F2}x, maxInFlight={concGw.MaxConcurrentSearches})");

        Console.WriteLine($"Bilibili Task 17 concurrency benchmark: sequential={swSeq.ElapsedMilliseconds}ms vs 4-way concurrent={swConc.ElapsedMilliseconds}ms ({speedup:F2}x speedup, peakInFlight={concGw.MaxConcurrentSearches}).");
    }

    private static async Task RunWaveB1RegressionChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-waveb1-");
        try
        {
            // 1. P0-6: Filtered-out Direct-ID videos MUST NOT keep ShouldCleanup = true (pre-scan AND post-scan SetCandidateFilter)
            var hugeVideoItem = MakeWorkshopItem(3900000001UL, "Huge Video 500MB", "") with
            {
                WallpaperType = "Video",
                FileSizeBytes = 500L * 1024 * 1024
            };
            var directVideo = MakeVideo(501, "BV1filt000001", "【4K动态壁纸】大体积视频",
                desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3900000001");

            var gwFilter = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new() { [hugeVideoItem.Id] = hugeVideoItem },
                decodedImages: new(),
                installedIds: []);
            var biliFilter = new MockBilibiliClient([directVideo], new(), new());
            using var coordPreFilter = new BilibiliHarvestCoordinator(biliFilter, gwFilter, null, null, new BilibiliHarvestHistoryStore(tempDir.FullName));
            await coordPreFilter.ScanWatchLaterAsync(
                new BilibiliHarvestOptions(
                    IsDryRun: true,
                    FetchDetailsAndPinnedComments: false,
                    CandidateFilter: new WorkshopCandidateFilter(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Scene" }, null)),
                null, null, CancellationToken.None);
            var preFiltered = coordPreFilter.Items.Single();
            check(preFiltered.Bucket == BilibiliHarvestBucket.HighConfidence
                && !preFiltered.ShouldSubscribe
                && preFiltered.SelectedWorkshopIds.Count == 0
                && !preFiltered.ShouldCleanup,
                "P0-6 pre-scan filter: filtered-out Direct-ID video has ShouldSubscribe=false AND ShouldCleanup=false");

            // Post-scan SetCandidateFilter tightening must ALSO clear ShouldCleanup
            using var coordPostFilter = new BilibiliHarvestCoordinator(biliFilter, gwFilter, null, null, new BilibiliHarvestHistoryStore(tempDir.FullName));
            await coordPostFilter.ScanWatchLaterAsync(
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false),
                null, null, CancellationToken.None);
            var postFiltered = coordPostFilter.Items.Single();
            check(postFiltered.ShouldSubscribe && postFiltered.ShouldCleanup,
                "P0-6 baseline: unfiltered Direct-ID video starts with ShouldSubscribe=true and ShouldCleanup=true");
            coordPostFilter.SetCandidateFilter(new WorkshopCandidateFilter(null, 100L * 1024 * 1024));
            check(!postFiltered.ShouldSubscribe && postFiltered.SelectedWorkshopIds.Count == 0 && !postFiltered.ShouldCleanup,
                "P0-6 post-scan SetCandidateFilter: tightening filter clears ShouldSubscribe AND ShouldCleanup");

            // 2. P0-7 & P1-12: Mid-batch delete exception still flushes history for prior items, and already-cleaned items never re-delete
            var vClean1 = MakeVideo(601, "BV1cln0000001", "【动态壁纸】清理测试1", desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3900000011");
            var vClean2 = MakeVideo(602, "BV1cln0000002", "【动态壁纸】清理测试2", desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3900000012");
            var vClean3 = MakeVideo(603, "BV1cln0000003", "【动态壁纸】清理测试3", desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3900000013");
            var ws11 = MakeWorkshopItem(3900000011UL, "Clean 1", "");
            var ws12 = MakeWorkshopItem(3900000012UL, "Clean 2", "");
            var ws13 = MakeWorkshopItem(3900000013UL, "Clean 3", "");

            var throwOnAid602 = new CleanupFaultBilibiliClient(
                [vClean1, vClean2, vClean3],
                throwOnRemoveAid: 602);
            var gwClean = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new() { [ws11.Id] = ws11, [ws12.Id] = ws12, [ws13.Id] = ws13 },
                decodedImages: new(),
                installedIds: []);
            var histDir = Path.Combine(tempDir.FullName, "hist-rollback");
            var histStore = new BilibiliHarvestHistoryStore(histDir);
            using var coordClean = new BilibiliHarvestCoordinator(throwOnAid602, gwClean, null, null, histStore);
            await coordClean.ScanWatchLaterAsync(new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false), null, null, CancellationToken.None);

            var execRes = await coordClean.ExecuteConfirmedActionsAsync(new BilibiliExecutionOptions(IsDryRun: false), null, CancellationToken.None);
            var flushedHist = histStore.LoadEntries();
            check(execRes.CleanedWatchLaterCount == 2
                && execRes.CleanupFailedCount == 1
                && flushedHist.Count == 2
                && flushedHist.Any(h => h.Aid == 601)
                && flushedHist.Any(h => h.Aid == 603),
                $"P0-7 mid-batch delete exception: per-item catch continues and flushes rollback history (cleaned={execRes.CleanedWatchLaterCount}, failed={execRes.CleanupFailedCount}, hist={flushedHist.Count})");

            // P1-12: Cleaned items must have ShouldCleanup=false and be excluded from summary/re-execute/SetCleanupForBucket
            var item601 = coordClean.Items.Single(x => x.Video.Aid == 601);
            var item603 = coordClean.Items.Single(x => x.Video.Aid == 603);
            check(item601.CleanedInSession && !item601.ShouldCleanup && item603.CleanedInSession && !item603.ShouldCleanup,
                "P1-12: cleaned items reset ShouldCleanup=false immediately");
            var summaryAfterClean = coordClean.BuildSummary(isDryRunOverride: false);
            check(summaryAfterClean.SelectedToCleanupVideoCount == 1,
                $"P1-12: BuildSummary counts only the 1 uncleaned failed item (got {summaryAfterClean.SelectedToCleanupVideoCount})");
            coordClean.SetItemCleanup(item601, true);
            coordClean.SetCleanupForBucket(BilibiliHarvestBucket.HighConfidence, true);
            check(!item601.ShouldCleanup && !item603.ShouldCleanup,
                "P1-12: SetItemCleanup and SetCleanupForBucket refuse to re-enable already-cleaned items");
            throwOnAid602.ThrowOnRemoveAid = -1;
            var secondExec = await coordClean.ExecuteConfirmedActionsAsync(new BilibiliExecutionOptions(IsDryRun: false), null, CancellationToken.None);
            check(secondExec.CleanedWatchLaterCount == 1 && throwOnAid602.RemovedAids.Count(a => a == 601) == 1 && throwOnAid602.RemovedAids.Count(a => a == 603) == 1,
                "P1-12: second execution never re-deletes already-cleaned items");

            // 3. P1-13: Steam Workshop Collection expansion returns child items and renders as Compilation
            const ulong collectionId = 3990000100UL;
            var colChild1 = MakeWorkshopItem(3990000101UL, "Col Child 1", "") with { SourceHint = "My Collection" };
            var colChild2 = MakeWorkshopItem(3990000102UL, "Col Child 2", "") with { SourceHint = "My Collection" };
            var colVideo = MakeVideo(701, "BV1coll000001", "【4K动态壁纸】精选合集",
                desc: $"合集链接：https://steamcommunity.com/sharedfiles/filedetails/?id={collectionId}");
            var colGw = new CollectionExpandingWorkshopGateway(collectionId, [colChild1, colChild2]);
            using var coordCol = new BilibiliHarvestCoordinator(new MockBilibiliClient([colVideo], new(), new()), colGw);
            await coordCol.ScanWatchLaterAsync(new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false), null, null, CancellationToken.None);
            var colRes = coordCol.Items.Single();
            check(colRes.Bucket == BilibiliHarvestBucket.HighConfidence
                && colRes.Candidates.Count == 2
                && colRes.SelectedWorkshopIds.OrderBy(x => x).SequenceEqual([colChild1.Id, colChild2.Id])
                && BilibiliCompareViewModel.ResolveCardTemplate(colRes) == BilibiliCardTemplateKind.Compilation
                && colGw.QueryCalls == 1,
                $"P1-13: Workshop collection expands to child items, caches mapping (calls={colGw.QueryCalls}), and dispatches Compilation template");

            // 4. P1-14: Inline bare Workshop ID search + 4+ IDs no truncation
            var w41 = MakeWorkshopItem(3910000001UL, "Multi 1", "");
            var w42 = MakeWorkshopItem(3910000002UL, "Multi 2", "");
            var w43 = MakeWorkshopItem(3910000003UL, "Multi 3", "");
            var w44 = MakeWorkshopItem(3910000004UL, "Multi 4", "");
            var gwMulti = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new() { [w41.Id] = w41, [w42.Id] = w42, [w43.Id] = w43, [w44.Id] = w44 },
                decodedImages: new(),
                installedIds: []);
            var manualItem = new BilibiliHarvestItem
            {
                Key = "BV1man0000001",
                Video = MakeVideo(801, "BV1man0000001", "【动态壁纸】待重搜"),
                Bucket = BilibiliHarvestBucket.Unmatched
            };
            using var coordManual = new BilibiliHarvestCoordinator(new MockBilibiliClient([], new(), new()), gwMulti);
            await coordManual.ReSearchItemAsync(manualItem, "3910000001", new BilibiliHarvestOptions(IsDryRun: true), CancellationToken.None);
            check(manualItem.Bucket == BilibiliHarvestBucket.HighConfidence
                && manualItem.MatchedTier == BilibiliMatchTier.Tier1DirectId
                && manualItem.DirectIds.ExplicitIds.SequenceEqual([w41.Id])
                && manualItem.SelectedWorkshopIds.SequenceEqual([w41.Id]),
                "P1-14: ReSearchItemAsync resolves bare 10-digit Workshop ID directly");

            await coordManual.ReSearchItemAsync(manualItem, "3910000001 3910000002 3910000003 3910000004",
                new BilibiliHarvestOptions(IsDryRun: true, MaxCandidatesPerVideo: 3), CancellationToken.None);
            check(manualItem.Candidates.Count == 4
                && manualItem.DirectIds.ExplicitIds.Length == 4
                && BilibiliCompareViewModel.ResolveCardTemplate(manualItem) == BilibiliCardTemplateKind.Compilation,
                $"P1-14: ReSearchItemAsync preserves all 4 direct IDs without truncating to 3 (cands={manualItem.Candidates.Count})");

            // 5. P1-18: Favorite pagination continues across pages of 20 invalid/deleted videos (Items=[], HasMore=true, RawCount=20)
            var validFavVideo = MakeVideo(901, "BV1fav0000001", "【4K动态壁纸】第二页有效壁纸",
                desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3910000001",
                sourceKind: BilibiliSourceKind.FavoriteFolder, sourceName: "测试收藏夹", mediaId: 123456);
            var pagedBili = new PagedDeletedFavoriteBilibiliClient(validFavVideo);
            using var coordFav = new BilibiliHarvestCoordinator(pagedBili, gwMulti);
            var favSummary = await coordFav.ScanFavoriteFolderAsync(123456, "测试收藏夹",
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false), null, null, CancellationToken.None);
            check(favSummary.TotalScanned == 1 && coordFav.Items.Single().Video.Aid == 901 && pagedBili.RequestedPages.SequenceEqual([1, 2]),
                $"P1-18: Favorite pagination continues past deleted-only page 1 to fetch page 2 (pages={string.Join(",", pagedBili.RequestedPages)})");

            // 6. P1-16: BilibiliApiClient handles data:null Watch Later & HTTP 502 HTML nav cleanly
            using var apiEdgeHandler = new FakeHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("/x/v2/history/toview/web"))
                    return Task.FromResult(JsonResp("""{"code":0,"message":"0","data":null}"""));
                if (url.Contains("/x/web-interface/nav"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502 Bad Gateway</html>") });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });
            var edgeDir = Path.Combine(tempDir.FullName, "api-edge");
            new BilibiliSessionStore(edgeDir).Save(new BilibiliSessionData("s", "j", "1", DateTimeOffset.UtcNow));
            using var edgeClient = new BilibiliApiClient(edgeDir, apiEdgeHandler, minRequestInterval: TimeSpan.Zero);
            var emptyWl = await edgeClient.GetWatchLaterAsync(CancellationToken.None);
            check(emptyWl.Count == 0, "P1-16: GetWatchLaterAsync handles {\"code\":0,\"data\":null} cleanly without throwing");
            bool navThrewHttp = false;
            try { _ = await edgeClient.GetAccountInfoAsync(CancellationToken.None); }
            catch (HttpRequestException) { navThrewHttp = true; }
            check(navThrewHttp, "P1-16: GetAccountInfoAsync throws HttpRequestException (not JsonException) on HTTP 502 HTML");

            // 7. P2-10: BilibiliAiBridge URL-in-bvid (>24 chars) extracts BV cleanly when aid is 0
            string urlInBvidJson = """
            {
              "format": "wallarchivist-bilibili-harvest-v1",
              "entries": [
                {
                  "bvid": "https://www.bilibili.com/video/BV1K8C1zaEb5/?spm_id_from=333.1007",
                  "aid": 0,
                  "title": "【动态壁纸】URL BV测试",
                  "workshopIds": [3910000001]
                }
              ]
            }
            """;
            var urlImport = BilibiliAiBridge.ImportAiHarvestJson(urlInBvidJson);
            check(urlImport.Entries.Count == 1 && urlImport.Entries[0].Bvid == "BV1K8C1zaEb5",
                $"P2-10: BilibiliAiBridge extracts BV from full URL >24 chars (got '{urlImport.Entries.FirstOrDefault()?.Bvid}')");

            // 8. P2-11: Tier-4 OCR multi-ID merges into item.DirectIds so Compilation template activates
            const int w = 64, h = 64;
            byte[] ocrArt = MakeArtwork(w, h, seed: 77);
            var ocrVideo = MakeVideo(950, "BV1ocr0000002", "【动态壁纸】无题双版本壁纸", cover: "mock://ocr/multi", desc: "小红车");
            var ocrBili = new MockBilibiliClient([ocrVideo], new(), new() { ["mock://ocr/multi"] = Encoding.UTF8.GetBytes("mock://ocr/multi") });
            var ocrGw = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new() { [w41.Id] = w41, [w42.Id] = w42 },
                decodedImages: new() { ["mock://ocr/multi"] = new(ocrArt, w, h) },
                installedIds: []);
            using var coordOcr = new BilibiliHarvestCoordinator(ocrBili, ocrGw, null,
                (_, _) => Task.FromResult<string?>("工坊ID：3910000001、3910000002"));
            await coordOcr.ScanWatchLaterAsync(new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: true), null, null, CancellationToken.None);
            var ocrItem = coordOcr.Items.Single();
            check(ocrItem.MatchedTier == BilibiliMatchTier.Tier4CoverOcr
                && ocrItem.DirectIds.ExplicitIds.Length == 2
                && BilibiliCompareViewModel.ResolveCardTemplate(ocrItem) == BilibiliCardTemplateKind.Compilation,
                "P2-11: Tier-4 OCR multi-ID merges explicit IDs into item.DirectIds and uses Compilation template");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static async Task RunRound2CheckpointResumeAndLruChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-r2-");
        try
        {
            // 1. Verify BilibiliHarvestItem no longer retains raw CoverImageBytes
            check(typeof(BilibiliHarvestItem).GetProperty("CoverImageBytes") is null,
                "R2 Mem P0-4: BilibiliHarvestItem no longer retains raw CoverImageBytes property");

            // 2. CheckpointStore round-trip, AccountMid scoping, atomic write & privacy zero-cookie check
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var v1 = MakeVideo(1001, "BV1r2cp00001", "【动态壁纸】初音未来 星空", cover: "https://i0.hdslb.com/1.jpg", desc: "工坊id 3920000001");
            var v2 = MakeVideo(1002, "BV1r2cp00002", "【动态壁纸】赛博朋克 霓虹雨夜", cover: "https://i0.hdslb.com/2.jpg", desc: "工坊id 3920000002");
            var v3 = MakeVideo(1003, "BV1r2cp00003", "日常做饭记录", cover: "https://i0.hdslb.com/3.jpg", desc: "家常菜");

            var w1 = MakeWorkshopItem(3920000001, "Miku Starry Night", "https://steamusercontent.com/w1.jpg") with { FileSizeBytes = 42L * 1024 * 1024, WallpaperType = "Scene", Resolution = "3840 x 2160" };
            var w1Alt = MakeWorkshopItem(3920000099, "Miku Alt", "https://steamusercontent.com/w1alt.jpg") with { FileSizeBytes = 18L * 1024 * 1024, WallpaperType = "Video", Resolution = "1920 x 1080" };
            var w2 = MakeWorkshopItem(3920000002, "Cyberpunk Neon Rain", "https://steamusercontent.com/w2.jpg") with { FileSizeBytes = 55L * 1024 * 1024, WallpaperType = "Scene", Resolution = "2560 x 1440" };

            var analyzed1 = new BilibiliHarvestItem
            {
                Key = v1.Bvid,
                Video = v1,
                SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
                Bucket = BilibiliHarvestBucket.HighConfidence,
                MatchedTier = BilibiliMatchTier.Tier1DirectId,
                DirectIds = new DirectWorkshopIdExtraction([w1.Id], [], HasExplicitId: true),
                CleanedTitle = new BilibiliCleanedTitle(v1.Title, "初音未来 星空", ["Miku"], ["4K"]),
                Candidates =
                [
                    new RankedCandidateResult(w1, 0.98f, 0.92f, 0.95f, true, false, true, ScreenshotMatchConfidence.High, "Exact ID"),
                    new RankedCandidateResult(w1Alt, 0.72f, 0.65f, 0.70f, false, false, false, ScreenshotMatchConfidence.Review, "Alt")
                ],
                ShouldSubscribe = true,
                ShouldCleanup = false,
                StatusNote = "工坊 ID 精确命中（100% 可信）",
                SubscribedInSession = false,
                CleanedInSession = false
            };
            analyzed1.SelectedWorkshopIds.Add(w1.Id);

            var cp = new BilibiliHarvestCheckpoint(
                Version: BilibiliHarvestCheckpointStore.CurrentVersion,
                AccountMid: 888777666L,
                Mode: BilibiliCheckpointMode.BuiltIn,
                UpdatedUtc: new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
                IsComplete: false,
                TotalQueuedVideos: 3,
                CompletedVideoCount: 1,
                SelectedSources: new BilibiliCheckpointSources(true, [42001L], ["壁纸收藏夹"]),
                FilterState: new BilibiliCheckpointFilterState("Scene", 200L * 1024 * 1024, 300, true),
                ActiveTab: BilibiliTabKey.HighConfidence,
                PendingVideoQueue: [v1, v2, v3],
                AnalyzedItems: [BilibiliHarvestCheckpointStore.ToSnapshot(analyzed1, activeCandidateIndex: 1)]);

            store.Save(cp);
            check(store.Exists && !File.Exists(store.CheckpointFilePath + ".tmp"),
                "R2 CheckpointStore writes atomically with no lingering .tmp file");

            // Privacy zero-cookie & zero-cover-bytes check
            string rawJson = File.ReadAllText(store.CheckpointFilePath, Encoding.UTF8);
            check(!rawJson.Contains("SESSDATA", StringComparison.OrdinalIgnoreCase)
                && !rawJson.Contains("bili_jct", StringComparison.OrdinalIgnoreCase)
                && !rawJson.Contains("DedeUserID", StringComparison.OrdinalIgnoreCase)
                && !rawJson.Contains("CoverImageBytes", StringComparison.OrdinalIgnoreCase),
                "R2 CheckpointStore privacy check: zero cookies and zero raw cover bytes serialized");

            var loadedSame = store.LoadForAccount(888777666L);
            var loadedOther = store.LoadForAccount(111222333L);
            var loadedAi = store.LoadForAccount(0);
            check(loadedSame is not null && loadedOther is null && loadedAi is null,
                "R2 CheckpointStore scopes BuiltIn checkpoints strictly to AccountMid");

            check(loadedSame is not null
                && !loadedSame.IsComplete
                && loadedSame.TotalQueuedVideos == 3
                && loadedSame.CompletedVideoCount == 1
                && loadedSame.PendingVideoQueue.Length == 3
                && loadedSame.SelectedSources.IncludeWatchLater
                && loadedSame.SelectedSources.FavoriteFolderIds.SequenceEqual([42001L])
                && loadedSame.FilterState.TypeTag == "Scene"
                && loadedSame.FilterState.MaxSizeBytes == 200L * 1024 * 1024
                && loadedSame.FilterState.MaxVideosToScan == 300
                && loadedSame.ActiveTab == BilibiliTabKey.HighConfidence
                && loadedSame.AnalyzedItems.Length == 1
                && loadedSame.AnalyzedItems[0].ActiveCandidateIndex == 1
                && loadedSame.AnalyzedItems[0].SelectedWorkshopIds.SequenceEqual([w1.Id])
                && loadedSame.AnalyzedItems[0].ShouldSubscribe
                && !loadedSame.AnalyzedItems[0].ShouldCleanup
                && loadedSame.AnalyzedItems[0].Candidates.Length == 2,
                "R2 CheckpointStore full metadata, candidate, selection, filter, and ActiveCandidateIndex round-trip");

            // AI Bridge checkpoint scoping (AccountMid == 0)
            var aiStore = new BilibiliHarvestCheckpointStore(Path.Combine(tempDir.FullName, "ai-cp"));
            var aiCp = cp with { Mode = BilibiliCheckpointMode.AiBridge, AccountMid = 9999L, IsComplete = true };
            aiStore.Save(aiCp);
            check(aiStore.LoadForAccount(0) is { AccountMid: 0, Mode: BilibiliCheckpointMode.AiBridge }
                && aiStore.LoadForAccount(9999L) is null,
                "R2 CheckpointStore normalizes AiBridge checkpoints to AccountMid=0");

            // Corrupt JSON tolerance
            File.WriteAllText(aiStore.CheckpointFilePath, "{corrupt json", Encoding.UTF8);
            check(aiStore.Load() is null, "R2 CheckpointStore handles corrupted checkpoint JSON gracefully");

            // 3. Resume filtering + end-to-end RestoreFromCheckpoint -> ResumeScanAsync
            var remainingFiltered = BilibiliHarvestCoordinator.FilterRemainingVideos(
                [v1, v2, v3],
                [v1.Bvid]);
            check(remainingFiltered.Length == 2
                && remainingFiltered[0].Bvid == v2.Bvid
                && remainingFiltered[1].Bvid == v3.Bvid,
                "R2 FilterRemainingVideos excludes already-completed keys and preserves queue order");

            var resumeBili = new MockBilibiliClient([], new(), new());
            var resumeGw = new MockHarvestWorkshopGateway(
                searchResponses: new(),
                idResponses: new() { [w2.Id] = w2 },
                decodedImages: new(),
                installedIds: []);
            using var resumeCoord = new BilibiliHarvestCoordinator(resumeBili, resumeGw, null, null, new BilibiliHarvestHistoryStore(tempDir.FullName));
            resumeCoord.RestoreFromCheckpoint(loadedSame!);

            // Verify restored user selection is preserved (ShouldCleanup was manually false on v1)
            check(resumeCoord.Items.Count == 1
                && resumeCoord.Items[0].Key == v1.Bvid
                && resumeCoord.Items[0].ShouldSubscribe
                && !resumeCoord.Items[0].ShouldCleanup,
                "R2 RestoreFromCheckpoint hydrates prior items and manual selections intact");

            var resumeSummary = await resumeCoord.ResumeScanAsync(
                loadedSame!.PendingVideoQueue,
                new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
                progress: null,
                onItemUpdated: null,
                CancellationToken.None);

            var resumedItems = resumeCoord.Items;
            check(resumeSummary.TotalScanned == 3
                && resumedItems.Count == 3
                && resumedItems[0].Key == v1.Bvid && !resumedItems[0].ShouldCleanup
                && resumedItems[1].Key == v2.Bvid && resumedItems[1].Bucket == BilibiliHarvestBucket.HighConfidence
                && resumedItems[2].Key == v3.Bvid && resumedItems[2].Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper,
                "R2 ResumeScanAsync appends remaining videos in deterministic order without losing prior selections or re-fetching pages");

            // 4. Mid-execution close P0-2: onSubscribed callback fires even when cancelled during cleanup
            var cancelBili = new CancellingCleanupBilibiliClient();
            using var execCoord = new BilibiliHarvestCoordinator(cancelBili, resumeGw, null, null, new BilibiliHarvestHistoryStore(tempDir.FullName));
            var execVideo = MakeVideo(2001, "BV1r2exec001", "【动态壁纸】执行取消测试", desc: "工坊id 3920000002");
            await execCoord.AnalyzeVideosAsync([execVideo], new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false), null, null, CancellationToken.None);
            execCoord.Items[0].ShouldCleanup = true;
            using var midCts = new CancellationTokenSource();
            cancelBili.CtsToCancel = midCts;
            int reportedSubCount = 0;
            bool threwCanceled = false;
            try
            {
                await execCoord.ExecuteConfirmedActionsAsync(
                    new BilibiliExecutionOptions(IsDryRun: false),
                    progress: null,
                    midCts.Token,
                    onSubscribed: c => reportedSubCount += c);
            }
            catch (OperationCanceledException)
            {
                threwCanceled = true;
            }
            check(threwCanceled && reportedSubCount == 1,
                "R2 P0-2: ExecuteConfirmedActionsAsync invokes onSubscribed before cleanup cancellation so MainPage still refreshes");

            // 5. Byte-budgeted LRU cache eviction (byte cap, entry cap, MRU promotion, oversize skip)
            var lru = new BilibiliImageByteLruCache(maxBytes: 100, maxEntries: 3);
            lru.Set("a", new byte[40]);
            lru.Set("b", new byte[40]);
            check(lru.Count == 2 && lru.TotalBytes == 80, "R2 LRU tracks count and total bytes accurately");

            // Promote 'a' to MRU so 'b' becomes LRU
            check(lru.TryGet("a", out var gotA) && gotA?.Length == 40, "R2 LRU TryGet hits and promotes entry");

            // Adding 40-byte 'c' exceeds 100-byte cap (80+40=120) -> must evict LRU 'b', keeping 'a' and 'c'
            lru.Set("c", new byte[40]);
            check(lru.Count == 2 && lru.TotalBytes == 80
                && lru.TryGet("a", out _) && lru.TryGet("c", out _) && !lru.TryGet("b", out _),
                "R2 LRU evicts least-recently-used entry on byte cap overflow");

            // Entry-cap eviction (maxEntries = 3): add 10-byte 'd' (total 90, 3 entries), then 10-byte 'e' -> evicts oldest ('a')
            lru.Set("d", new byte[10]);
            lru.Set("e", new byte[10]);
            check(lru.Count == 3 && lru.TotalBytes <= 100 && !lru.TryGet("a", out _) && lru.TryGet("e", out _),
                "R2 LRU enforces maxEntries cap");

            // Oversize entry (> maxBytes) is not cached and doesn't blow budget
            lru.Set("huge", new byte[101]);
            check(!lru.TryGet("huge", out _) && lru.TotalBytes <= 100,
                "R2 LRU ignores single entries larger than MaxBytes");

            lru.Clear();
            check(lru.Count == 0 && lru.TotalBytes == 0, "R2 LRU Clear resets count and total bytes to zero");

            // Coordinator unified cache API check
            resumeCoord.CacheCoverBytes("https://i0.hdslb.com/x.jpg", [1, 2, 3, 4]);
            resumeCoord.CachePreviewBytes(555UL, [5, 6, 7]);
            check(resumeCoord.TryGetCachedCoverBytes("https://i0.hdslb.com/x.jpg", out var covBytes) && covBytes?.Length == 4
                && resumeCoord.TryGetCachedPreviewBytes(555UL, out var prevBytes) && prevBytes?.Length == 3,
                "R2 Coordinator shares unified byte-budgeted LRU cache across Bilibili covers and Workshop previews");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private sealed class CancellingCleanupBilibiliClient : IBilibiliApiClient
    {
        public CancellationTokenSource? CtsToCancel { get; set; }
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            CtsToCancel?.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            RemoveFromWatchLaterAsync(aid, ct);
    }

    private sealed class CleanupFaultBilibiliClient(IReadOnlyList<BilibiliVideoItem> videos, long throwOnRemoveAid) : IBilibiliApiClient
    {
        public long ThrowOnRemoveAid { get; set; } = throwOnRemoveAid;
        public List<long> RemovedAids { get; } = [];
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult(videos);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            if (aid == ThrowOnRemoveAid)
                throw new HttpRequestException("Simulated transient network error");
            RemovedAids.Add(aid);
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    }

    private sealed class CollectionExpandingWorkshopGateway(ulong collectionId, WorkshopRemoteItem[] children) : IWorkshopSearchGateway
    {
        public int QueryCalls { get; private set; }
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, page));
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct)
        {
            QueryCalls++;
            if (expandCollections && ids.Contains(collectionId))
                return Task.FromResult(new WorkshopDetailsLookupResult(children, [], ExpandedCollections: 1));
            return Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));
        }
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload,
            IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(ids.ToHashSet(), new HashSet<ulong>(), ids.ToHashSet(), new HashSet<ulong>(), new HashSet<ulong>()));
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private sealed class PagedDeletedFavoriteBilibiliClient(BilibiliVideoItem page2Item) : IBilibiliApiClient
    {
        public List<int> RequestedPages { get; } = [];
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct)
        {
            RequestedPages.Add(page);
            if (page == 1)
                return Task.FromResult(new BilibiliFavoritePage([], HasMore: true, TotalCount: 21, RawCount: 20));
            return Task.FromResult(new BilibiliFavoritePage([page2Item], HasMore: false, TotalCount: 21, RawCount: 1));
        }
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class InstrumentedBilibiliClient(
        IReadOnlyList<BilibiliVideoItem> watchLater,
        Dictionary<long, string> pinnedComments,
        Dictionary<string, byte[]> coverBytes,
        List<string>? trace = null) : IBilibiliApiClient
    {
        private int _detailCalls;
        private int _pinnedCalls;
        private int _coverDownloads;

        public int DetailCallCount => Volatile.Read(ref _detailCalls);
        public int PinnedCallCount => Volatile.Read(ref _pinnedCalls);
        public int CoverDownloadCount => Volatile.Read(ref _coverDownloads);

        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult(watchLater);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0));

        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct)
        {
            Interlocked.Increment(ref _detailCalls);
            if (trace is not null) lock (trace) trace.Add($"detail:{bvid}");
            var v = watchLater.FirstOrDefault(x => x.Bvid == bvid);
            return Task.FromResult(v is null ? null : new BilibiliVideoDetail(v.Aid, v.Bvid, v.Title, v.Description, v.CoverUrl, v.CategoryName, v.OwnerName, v.OwnerMid, v.DurationSeconds, v.Tags));
        }

        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct)
        {
            Interlocked.Increment(ref _pinnedCalls);
            if (trace is not null) lock (trace) trace.Add($"pinned:{aid}");
            return Task.FromResult(pinnedComments.TryGetValue(aid, out var text) ? text : null);
        }

        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct)
        {
            Interlocked.Increment(ref _coverDownloads);
            if (trace is not null) lock (trace) trace.Add($"cover:{coverUrl}");
            return Task.FromResult(coverBytes.TryGetValue(coverUrl, out var bytes) ? bytes : null);
        }

        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    }

    private sealed class InstrumentedWorkshopGateway(
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResponses,
        Dictionary<ulong, WorkshopRemoteItem> idResponses,
        Dictionary<string, DecodedImageBuffer> decodedImages,
        List<string>? trace = null,
        int searchDelayMs = 0) : IWorkshopSearchGateway
    {
        private int _searchCalls;
        private int _queryByIdsCalls;
        private int _inFlightSearches;
        private int _maxConcurrentSearches;

        public int SearchCallCount => Volatile.Read(ref _searchCalls);
        public int QueryByIdsCallCount => Volatile.Read(ref _queryByIdsCalls);
        public int MaxConcurrentSearches => Volatile.Read(ref _maxConcurrentSearches);

        public async Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            Interlocked.Increment(ref _searchCalls);
            if (trace is not null) lock (trace) trace.Add($"search:{query}");
            int active = Interlocked.Increment(ref _inFlightSearches);
            int prevMax;
            do
            {
                prevMax = Volatile.Read(ref _maxConcurrentSearches);
                if (active <= prevMax) break;
            } while (Interlocked.CompareExchange(ref _maxConcurrentSearches, active, prevMax) != prevMax);

            try
            {
                if (searchDelayMs > 0)
                    await Task.Delay(searchDelayMs, ct);
                var items = searchResponses.TryGetValue(query, out var list) ? list : [];
                return new WorkshopSearchPage(items, (uint)items.Count, page);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightSearches);
            }
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct)
        {
            Interlocked.Increment(ref _queryByIdsCalls);
            if (trace is not null) lock (trace) trace.Add($"queryIds:{ids.Count}");
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids.Distinct())
            {
                if (idResponses.TryGetValue(id, out var item)) found.Add(item);
                else missing.Add(id);
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(decodedImages.ContainsKey(previewUrl) ? Encoding.UTF8.GetBytes(previewUrl) : null);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct)
        {
            string key = Encoding.UTF8.GetString(encodedBytes);
            return Task.FromResult(decodedImages.TryGetValue(key, out var img) ? img : null);
        }

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
