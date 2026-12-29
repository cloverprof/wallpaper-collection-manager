using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace WallArchivist.Services
{
    public interface ISteamLibraryService
    {
        List<string> GetAllSteamLibraryPaths();
        string? GetSteamPath();
    }

    public class SteamLibraryService : ISteamLibraryService
    {
        internal const string CustomSteamPathsFileName = "custom-steam-paths.json";

        public string? GetSteamPath()
        {
            static string? ReadRegistryValue(RegistryKey hive, string subKey, string valueName)
            {
                try
                {
                    using RegistryKey? key = hive.OpenSubKey(subKey);
                    return key?.GetValue(valueName) is string s && !string.IsNullOrWhiteSpace(s) ? s : null;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error reading registry: {ex.Message}");
                    return null;
                }
            }

            string? programFilesX86 = null;
            try
            {
                programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.WriteLine($"Error probing default Steam path: {ex.Message}");
            }

            return ResolveSteamPathCore(
                hkcuSteamPath: () => ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                wow64InstallPath: () => ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                hklmInstallPath: () => ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
                programFilesX86Dir: programFilesX86,
                customPaths: LoadCustomLibraryPaths());
        }

        internal static string? ResolveSteamPathCore(
            Func<string?> hkcuSteamPath,
            Func<string?> wow64InstallPath,
            Func<string?> hklmInstallPath,
            string? programFilesX86Dir,
            IReadOnlyList<string> customPaths)
        {
            static bool LooksLikeExistingSteamInstall(string path)
            {
                try
                {
                    return Directory.Exists(path)
                        && (File.Exists(Path.Combine(path, "steam.exe"))
                            || Directory.Exists(Path.Combine(path, "steamapps")));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return false;
                }
            }

            // Try registry in priority order: HKCU -> 32-bit WOW6432Node on 64-bit Windows -> native HKLM.
            // Prefer an existing on-disk install so a stale registry key from an old OS/drive never masks a live install.
            string? firstNonEmptyRegistry = null;
            Func<string?>[] probes = [hkcuSteamPath, wow64InstallPath, hklmInstallPath];
            foreach (var probe in probes)
            {
                string? candidate = probe();
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                firstNonEmptyRegistry ??= candidate;
                if (LooksLikeExistingSteamInstall(candidate))
                    return candidate;
            }

            // Fallback: standard Program Files (x86)\Steam when portable or after OS reinstall
            if (!string.IsNullOrWhiteSpace(programFilesX86Dir))
            {
                try
                {
                    string defaultSteam = Path.Combine(programFilesX86Dir, "Steam");
                    if (LooksLikeExistingSteamInstall(defaultSteam))
                        return defaultSteam;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Console.WriteLine($"Error probing default Steam path: {ex.Message}");
                }
            }

            // Fallback: user-configured custom Steam root
            foreach (string custom in customPaths)
            {
                if (string.IsNullOrWhiteSpace(custom)) continue;
                try
                {
                    if (File.Exists(Path.Combine(custom, "steam.exe"))
                        || File.Exists(Path.Combine(custom, "steamapps", "libraryfolders.vdf")))
                    {
                        return custom;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Skip malformed custom path
                }
            }

            return firstNonEmptyRegistry;
        }

        internal static List<string> ParseLibraryFoldersVdf(string content)
        {
            var paths = new List<string>();
            if (string.IsNullOrWhiteSpace(content)) return paths;

            string[] lines = content.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string trimmedLine = line.Trim();
                int firstQuote = trimmedLine.IndexOf('"');
                if (firstQuote == -1) continue;
                int secondQuote = trimmedLine.IndexOf('"', firstQuote + 1);
                if (secondQuote == -1) continue;

                string key = trimmedLine.Substring(firstQuote + 1, secondQuote - firstQuote - 1);
                if (!string.Equals(key, "path", StringComparison.OrdinalIgnoreCase)) continue;

                int thirdQuote = trimmedLine.IndexOf('"', secondQuote + 1);
                if (thirdQuote == -1) continue;
                int fourthQuote = trimmedLine.IndexOf('"', thirdQuote + 1);
                if (fourthQuote == -1) continue;

                string path = trimmedLine.Substring(thirdQuote + 1, fourthQuote - thirdQuote - 1)
                    .Trim()
                    .Replace("\\\\", "\\");
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path);
            }
            return paths;
        }

        internal static string? NormalizeLibraryRootPath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return null;
            try
            {
                string full = Path.GetFullPath(rawPath.Trim());
                string? root = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(root)
                    && string.Equals(
                        full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return root;
                }
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        public static string? ResolveLibraryRootFromUserFolder(string? selectedFolder)
        {
            string? fullPath = NormalizeLibraryRootPath(selectedFolder);
            if (string.IsNullOrEmpty(fullPath) || !Directory.Exists(fullPath))
                return null;

            static bool IsLibraryRoot(string candidate) =>
                Directory.Exists(Path.Combine(candidate, "steamapps", "workshop", "content", "431960"))
                || File.Exists(Path.Combine(candidate, "steamapps", "appmanifest_431960.acf"))
                || File.Exists(Path.Combine(candidate, "steam.exe"))
                || Directory.Exists(Path.Combine(candidate, "steamapps"));

            if (IsLibraryRoot(fullPath))
                return fullPath;

            // Walk upward if the user selected steamapps, workshop, content, 431960, or wallpaper_engine
            var dir = new DirectoryInfo(fullPath);
            for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                if (string.Equals(dir.Name, "steamapps", StringComparison.OrdinalIgnoreCase))
                {
                    if (dir.Parent is { } root && Directory.Exists(root.FullName))
                        return NormalizeLibraryRootPath(root.FullName);
                }
                if (IsLibraryRoot(dir.FullName))
                    return NormalizeLibraryRootPath(dir.FullName);
            }

            return null;
        }

        public static List<string> LoadCustomLibraryPaths(string? profileDirectory = null)
        {
            var result = new List<string>();
            string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
            string file = Path.Combine(dir, CustomSteamPathsFileName);
            if (!File.Exists(file)) return result;

            string[]? parsed;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                parsed = JsonSerializer.Deserialize(fs, WallArchivist.Classification.DefaultCompactJsonContext.Default.StringArray);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                Console.WriteLine($"Error loading custom Steam paths: {ex.Message}");
                return result;
            }

            if (parsed is null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in parsed)
            {
                try
                {
                    string? norm = NormalizeLibraryRootPath(raw);
                    if (!string.IsNullOrEmpty(norm) && Directory.Exists(norm) && seen.Add(norm))
                        result.Add(norm);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Console.WriteLine($"Skipping invalid custom Steam path entry: {ex.Message}");
                }
            }

            return result;
        }

        public static bool TryAddCustomLibraryPath(string selectedFolder, out string? resolvedRoot, string? profileDirectory = null)
        {
            resolvedRoot = ResolveLibraryRootFromUserFolder(selectedFolder);
            if (string.IsNullOrWhiteSpace(resolvedRoot))
                return false;

            string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
            Directory.CreateDirectory(dir);
            var paths = LoadCustomLibraryPaths(dir);
            if (!paths.Contains(resolvedRoot, StringComparer.OrdinalIgnoreCase))
                paths.Add(resolvedRoot);

            string file = Path.Combine(dir, CustomSteamPathsFileName);
            string temp = $"{file}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(fs, paths, WallArchivist.Classification.DefaultCompactJsonContext.Indented.ListString);
                File.Move(temp, file, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Error saving custom Steam paths: {ex.Message}");
                return false;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        public List<string> GetAllSteamLibraryPaths()
        {
            List<string> libraryPaths = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddLibrary(string? rawPath)
            {
                string? normalized = NormalizeLibraryRootPath(rawPath);
                if (!string.IsNullOrEmpty(normalized) && Directory.Exists(normalized) && seen.Add(normalized))
                    libraryPaths.Add(normalized);
            }

            void ReadLibraryFoldersVdf(string steamRoot)
            {
                string libraryFoldersPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
                if (!File.Exists(libraryFoldersPath)) return;
                try
                {
                    foreach (string parsedPath in ParseLibraryFoldersVdf(File.ReadAllText(libraryFoldersPath)))
                        TryAddLibrary(parsedPath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error parsing libraryfolders.vdf: {ex.Message}");
                }
            }

            // Get main Steam path
            string? steamPath = GetSteamPath();
            if (!string.IsNullOrEmpty(steamPath))
            {
                TryAddLibrary(steamPath);
                ReadLibraryFoldersVdf(steamPath);
            }

            // Include user-configured custom Steam/library folders (portable Steam / OS reinstall fallback)
            foreach (string customPath in LoadCustomLibraryPaths())
            {
                TryAddLibrary(customPath);
                ReadLibraryFoldersVdf(customPath);
            }

            return libraryPaths;
        }
    }
}
