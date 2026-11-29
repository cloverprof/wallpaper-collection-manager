using System.IO;
using System.Text.Json;

namespace WallpaperDockWinUI.Classification;

internal static class ClassificationExchange
{
    public static Task WriteAsync(Stream output, IEnumerable<ClassificationInput> inputs,
        IReadOnlyList<string> keywords, ClassificationRules rules)
    {
        var entries = inputs.Where(item => item.WorkshopId is not null)
            .Select(item => new
            {
                item.WorkshopId, item.Title, item.Type, item.WorkshopTags, item.AuthorId, item.AuthorName
            });
        return JsonSerializer.SerializeAsync(output, new
        {
            version = ClassificationRules.CurrentVersion, entries, titleKeywords = keywords, rules
        }, ClassificationRules.JsonOptions);
    }
}
