using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal static class UiText
{
    // Load the small XAML Resources section (~191 entries) separately from the large English dictionary
    // (~4,642 entries, ~405 KB) using streaming Utf8JsonReader so Chinese cold-start skips ~96% of
    // UiText.json, avoids JsonSerializer reflection warmup, and retains 0 unused English entries.
    private static readonly Lazy<Dictionary<string, string>> ResourcesCatalog = new(() => LoadSection("Resources"));
    private static readonly Lazy<Dictionary<string, string>> EnglishCatalog = new(() => LoadSection("English"));
    private static string PreferencePath => Path.Combine(LocalDataPaths.ProfileDirectory, "language.txt");

    internal static bool IsEnglish { get; private set; }
    internal static bool IsEnglishCatalogLoaded => EnglishCatalog.IsValueCreated;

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
        ? EnglishCatalog.Value.GetValueOrDefault(chinese, chinese) : chinese;

    internal static string Format(FormattableString text) =>
        string.Format(CultureInfo.CurrentCulture, Get(text.Format), text.GetArguments());

    internal static IEnumerable<KeyValuePair<string, string>> XamlResources() =>
        ResourcesCatalog.Value.Select(pair => KeyValuePair.Create(pair.Key, Get(pair.Value)));

    private static Dictionary<string, string> LoadSection(string sectionName)
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json")
            ?? throw new InvalidOperationException("The interface text catalog is missing.");
        int length = checked((int)stream.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.ReadExactly(rented, 0, length);
            return ParseSectionFromUtf8(rented.AsSpan(0, length), sectionName);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static Dictionary<string, string> ParseSectionFromUtf8(ReadOnlySpan<byte> utf8, string sectionName)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
            utf8 = utf8[3..];

        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("The interface text catalog is empty.");

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            bool match = reader.ValueTextEquals(sectionName);
            if (!reader.Read())
                break;

            if (!match)
            {
                reader.Skip();
                continue;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"The interface text catalog section '{sectionName}' is invalid.");

            int initialCapacity = string.Equals(sectionName, "English", StringComparison.Ordinal) ? 4800 : 256;
            var dict = new Dictionary<string, string>(initialCapacity, StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;
                string key = reader.GetString() ?? "";
                if (!reader.Read())
                    break;
                if (reader.TokenType == JsonTokenType.String)
                    dict[key] = reader.GetString() ?? "";
                else if (reader.TokenType != JsonTokenType.Null)
                    reader.Skip();
            }
            return dict;
        }

        throw new InvalidDataException($"The interface text catalog section '{sectionName}' is missing.");
    }
}
