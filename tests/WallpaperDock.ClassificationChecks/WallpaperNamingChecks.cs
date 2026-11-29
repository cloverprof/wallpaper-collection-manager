using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;

internal static class WallpaperNamingChecks
{
    internal static void Run(string profile, FavoritesService favorites, string project, Action<bool, string> check)
    {
        var wallpaper = new WallpaperInfo { ProjectJsonPath = project, Title = "雨夜", Alias = "Kept title" };
        var work = new ClassificationTag(new(FacetKind.Work, "waves"), "鸣潮", "");
        var character = new ClassificationTag(new(FacetKind.Character, "waves/shore"), "鸣潮 › 守岸人", "", NameInWork: "守岸人");
        var rule = new WallpaperNamingRule(WallpaperNamingMode.Prefix, [FacetKind.Character, FacetKind.Work],
            " · ", RequireAllKinds: true, Overwrite: false);
        check(rule.Preview([wallpaper], _ => [work, character]) is { Preserved: 1, Changes.Count: 0 },
            "Existing names are protected by default");

        rule = rule with { Overwrite = true };
        var preview = rule.Preview([wallpaper, wallpaper], _ => [work, character]);
        check(preview.Changes is [{ Before: "Kept title", After: "守岸人 · 鸣潮 · 雨夜" }],
            "The prefix uses ordered tags and the original name and deduplicates wallpaper paths");
        check(rule.Preview([wallpaper], _ => [work]) is { MissingTags: 1, Changes.Count: 0 },
            "Requiring all kinds skips missing tags");
        var replace = rule with { Mode = WallpaperNamingMode.Replace, RequireAllKinds = false };
        check(replace.Preview([wallpaper], _ => [work]).Changes is [{ After: "鸣潮" }],
            "Replacement can use only the available tags");

        string metadataPath = Path.Combine(profile, "metadata.json");
        var change = preview.Changes.Single();
        var saved = favorites.SetDisplayNames(new Dictionary<string, (string?, string?)>
        {
            [project] = (change.Previous, change.Name)
        });
        check(saved[project] is { Alias: "Kept title", CustomDisplayName: "守岸人 · 鸣潮 · 雨夜" },
            "Saving retains the original classification alias");
        wallpaper.DisplayNameOverride = saved[project].DisplayNameOverride;
        check(rule.Preview([wallpaper], _ => [work, character]) is { Unchanged: 1, Changes.Count: 0 },
            "Repeating a naming rule does not stack prefixes");

        favorites.SetR18(project, true);
        favorites.AddGroupToWallpaper(project, "Another");
        favorites.RemoveGroupFromWallpaper(project, "Another");
        check(favorites.GetAllMetadataMap()[project] is { CustomDisplayName: "守岸人 · 鸣潮 · 雨夜", IsR18: true }
            && favorites.GetGroups(project)?.SequenceEqual(["Keep"]) == true,
            "Other metadata edits preserve display names");

        string before = File.ReadAllText(metadataPath);
        try
        {
            favorites.SetDisplayNames(new Dictionary<string, (string?, string?)>
            {
                [Path.Combine(profile, "unused.json")] = (null, "new"),
                [project] = ("stale", "new")
            });
            throw new Exception("Accepted a stale naming preview.");
        }
        catch (InvalidOperationException)
        {
            check(File.ReadAllText(metadataPath) == before, "A stale preview cannot partially rename other wallpapers");
        }

        var restore = rule with { Mode = WallpaperNamingMode.Restore };
        var reset = restore.Preview([wallpaper], _ => []).Changes.Single();
        favorites.SetDisplayNames(new Dictionary<string, (string?, string?)> { [project] = (reset.Previous, reset.Name) });
        var reloaded = new FavoritesService().GetAllMetadataMap()[project];
        check(reloaded is { Alias: "Kept title", CustomDisplayName: null, IsR18: true }
            && File.ReadAllText(metadataPath + ".previous") == before,
            "Restoring the original title survives restart and leaves a metadata backup");
    }
}
