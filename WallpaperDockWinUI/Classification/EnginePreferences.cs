using System.IO;
using System.Text.Json;

namespace WallpaperDockWinUI.Classification;

internal static class EnginePreferences
{
    public static Dictionary<string, List<string>> Read(IEnumerable<string> steamLibraries)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string library in steamLibraries)
        {
            string path = Path.Combine(library, "steamapps", "common", "wallpaper_engine", "config.json");
            if (!File.Exists(path)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                var profiles = document.RootElement.EnumerateObject()
                    .Where(property => property.Value.ValueKind == JsonValueKind.Object).ToArray();
                var profile = profiles.FirstOrDefault(property =>
                    property.Name.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase));
                var configuration = profile.Value.ValueKind == JsonValueKind.Object
                    ? profile.Value : profiles.Length == 1 ? profiles[0].Value : default;
                if (configuration.ValueKind == JsonValueKind.Undefined
                    || !GetObject(configuration, "general", out var general)
                    || !GetObject(general, "browser", out var browser)
                    || !GetObject(browser, "explore", out var explore))
                    continue;
                ReadList(explore, "favorites", "Wallpaper Engine 收藏");
                ReadList(explore, "liked", "Wallpaper Engine 喜欢");
                ReadList(explore, "disliked", "Wallpaper Engine 不喜欢");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not read Wallpaper Engine preferences: {ex.Message}");
            }
        }
        return result;

        void ReadList(JsonElement parent, string key, string label)
        {
            if (!parent.TryGetProperty(key, out var items) || items.ValueKind != JsonValueKind.Array) return;
            foreach (var item in items.EnumerateArray())
            {
                string? id = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Number => item.GetRawText(),
                    _ => null
                };
                if (id is null || !ulong.TryParse(id, out ulong number) || number == 0) continue;
                id = number.ToString();
                if (!result.TryGetValue(id, out var preferences)) result[id] = preferences = [];
                if (!preferences.Contains(label, StringComparer.Ordinal)) preferences.Add(label);
            }
        }
    }

    private static bool GetObject(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
}
