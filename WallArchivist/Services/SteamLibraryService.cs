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
            // Try to get Steam path from registry (HKCU, 32-bit WOW6432Node on 64-bit Windows, and native HKLM)
            try
            {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (key?.GetValue("SteamPath") is string steamPath && !string.IsNullOrWhiteSpace(steamPath))
                        return steamPath;
                }

                using (RegistryKey? wow64Key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                {
                    if (wow64Key?.GetValue("InstallPath") is string wow64Path && !string.IsNullOrWhiteSpace(wow64Path))
                        return wow64Path;
                }

                using (RegistryKey? localKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                {
                    if (localKey?.GetValue("InstallPath") is string localPath && !string.IsNullOrWhiteSpace(localPath))
                        return localPath;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading registry: {ex.Message}");
            }

            // Fallback: standard Program Files (x86)\Steam when portable or after OS reinstall
            try
            {
                string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(programFilesX86))
                {
                    string defaultSteam = Path.Combine(programFilesX86, "Steam");
                    if (File.Exists(Path.Combine(defaultSteam, "steam.exe"))
                        || Directory.Exists(Path.Combine(defaultSteam, "steamapps")))
                    {
                        return defaultSteam;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.WriteLine($"Error probing default Steam path: {ex.Message}");
            }

            // Fallback: user-configured custom Steam root
            foreach (string custom in LoadCustomLibraryPaths())
            {
                if (File.Exists(Path.Combine(custom, "steam.exe"))
                    || File.Exists(Path.Combine(custom, "steamapps", "libraryfolders.vdf")))
                {
                    return custom;
                }
            }

            return null;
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
                parsed = JsonSerializer.Deserialize<string[]>(fs);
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
                    JsonSerializer.Serialize(fs, paths, new JsonSerializerOptions { WriteIndented = true });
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
                    string content = File.ReadAllText(libraryFoldersPath);
                    string[] lines = content.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string line in lines)
                    {
                        string trimmedLine = line.Trim();
                        if (trimmedLine.Contains("path"))
                        {
                            int firstQuote = trimmedLine.IndexOf('"');
                            if (firstQuote != -1)
                            {
                                int secondQuote = trimmedLine.IndexOf('"', firstQuote + 1);
                                if (secondQuote != -1)
                                {
                                    int thirdQuote = trimmedLine.IndexOf('"', secondQuote + 1);
                                    if (thirdQuote != -1)
                                    {
                                        int fourthQuote = trimmedLine.IndexOf('"', thirdQuote + 1);
                                        if (fourthQuote != -1)
                                        {
                                            string path = trimmedLine.Substring(thirdQuote + 1, fourthQuote - thirdQuote - 1);
                                            path = path.Trim().Replace("\\\\", "\\");
                                            TryAddLibrary(path);
                                        }
                                    }
                                }
                            }
                        }
                    }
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
