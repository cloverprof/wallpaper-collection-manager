using WallpaperDockWinUI.Classification;

internal static class WallpaperSetChecks
{
    internal static void Run(string profile, Action<bool, string> check)
    {
        var store = new WallpaperSetStore(profile);
        store.Load();
        var set = store.CreateFolder(null, "Test");
        var separate = store.CreateFolder(null, "Separate");
        var custom = store.CreateFolder(set, "Custom");
        var first = new WallpaperSetItem("workshop:12", "First");
        var second = new WallpaperSetItem("workshop:34", "Second");
        check(store.AddWallpapers(set, [first, first, second]) == 2 && store.AddWallpapers(set, [first]) == 0,
            "Batch add deduplicates wallpaper references in the destination");

        var import = new WallpaperSetImport("Series", [first], [new("Character", [second], [])]);
        var imported = store.ImportFolder(set, import);
        var importedAgain = store.ImportFolder(set, import);
        var character = store.Children(imported.Id).Single();
        check(importedAgain.Name == "Series (2)" && character.Wallpapers.SequenceEqual([second]),
            "Whole-folder imports retain all levels and preserve an existing same-named folder");

        check(!store.MoveTargets(set, imported.Id).Any(folder => folder.Id == character.Id || folder.Id == separate),
            "Folder movement excludes its own descendants and other sets");
        store.MoveFolder(imported.Id, custom);
        store.RenameFolder(character.Id, "Renamed");
        store.MoveWallpaper(set, imported.Id, first.Key);
        var reloaded = new WallpaperSetStore(profile);
        reloaded.Load();
        check(reloaded.PathTo(character.Id).Select(folder => folder.Name).SequenceEqual(["Test", "Custom", "Series", "Renamed"])
            && reloaded.Get(set).Wallpapers.SequenceEqual([second]) && reloaded.Get(imported.Id).Wallpapers.SequenceEqual([first]),
            "Moves and renames persist and moving a duplicate leaves one destination reference");
        check(reloaded.WallpapersIn([set, imported.Id]).SequenceEqual([second, first, second, first, second]),
            "Selecting a whole wallpaper set includes descendants without visiting a selected branch twice");
        reloaded.RemoveFolder(custom);
        check(!reloaded.Children(set).Any(folder => folder.Id == custom) && reloaded.Children(set).Single().Id == importedAgain.Id,
            "Removing a branch leaves sibling folders and their references intact");
    }
}
