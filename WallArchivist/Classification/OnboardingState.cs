using System.IO;
using System.Text.Json;

namespace WallArchivist.Classification;

internal sealed record OnboardingRecord(int Version, bool Dismissed, DateTimeOffset SeenAt);

internal static class OnboardingState
{
    public const int CurrentVersion = 1;
    public const string FileName = "onboarding.state.json";

    /// <summary>
    /// Atomically claims the one-time first-run onboarding trigger.
    /// Returns true ONLY if no prior onboarding state exists AND the marker was persisted cleanly,
    /// guaranteeing the dialog never re-triggers on subsequent launches even if dismissed or closed early.
    /// </summary>
    public static bool TryClaimFirstRun(string profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) return false;
        string path = Path.Combine(profileDirectory, FileName);
        if (File.Exists(path)) return false;

        try
        {
            Directory.CreateDirectory(profileDirectory);
            var record = new OnboardingRecord(CurrentVersion, Dismissed: true, DateTimeOffset.UtcNow);
            string json = JsonSerializer.Serialize(record, ClassificationRules.JsonOptions);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.Write(json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Never loop if file already raced into existence or folder is read-only.
            return false;
        }
    }

    public static bool HasSeen(string profileDirectory) =>
        !string.IsNullOrWhiteSpace(profileDirectory) && File.Exists(Path.Combine(profileDirectory, FileName));
}
