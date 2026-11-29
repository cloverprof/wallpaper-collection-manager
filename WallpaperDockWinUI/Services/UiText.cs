using System.Globalization;
using System.IO;
using System.Text.Json;
using WallpaperDockWinUI.Classification;

namespace WallpaperDockWinUI.Services;

internal static class UiText
{
    private sealed record Catalog(Dictionary<string, string> Resources, Dictionary<string, string> English);

    private static readonly Lazy<Catalog> Translations = new(LoadCatalog);
    private static string PreferencePath => Path.Combine(LocalDataPaths.ProfileDirectory, "language.txt");

    internal static bool IsEnglish { get; private set; }

    internal static void Initialize()
    {
        try
        {
            IsEnglish = string.Equals(File.ReadAllText(PreferencePath).Trim(), "en-US", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            IsEnglish = false;
        }
    }

    internal static void SavePreference(bool english) =>
        ClassificationStore.WriteAtomic(PreferencePath, english ? "en-US" : "zh-CN");

    internal static string Get(string chinese) => IsEnglish
        ? Translations.Value.English.GetValueOrDefault(chinese, chinese) : chinese;

    internal static string Format(FormattableString text) =>
        string.Format(CultureInfo.CurrentCulture, Get(text.Format), text.GetArguments());

    internal static IEnumerable<KeyValuePair<string, string>> XamlResources() =>
        Translations.Value.Resources.Select(pair => KeyValuePair.Create(pair.Key, Get(pair.Value)));

    private static Catalog LoadCatalog()
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json")
            ?? throw new InvalidOperationException("The interface text catalog is missing.");
        return JsonSerializer.Deserialize<Catalog>(stream)
            ?? throw new InvalidDataException("The interface text catalog is empty.");
    }
}
