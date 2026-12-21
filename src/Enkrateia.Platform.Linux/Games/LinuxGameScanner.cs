using System.Text.Json;
using System.Text.RegularExpressions;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;

namespace Enkrateia.Platform.Linux.Games;

/// <summary>
/// Discovers installed Linux games and launchers across Steam (~/.local/share/Steam/steamapps),
/// Lutris (~/.local/share/lutris/games), Heroic Games Launcher (~/.config/heroic), and XDG .desktop entries.
/// </summary>
public sealed partial class LinuxGameScanner : IGameScanner
{
    private readonly string _homeDirectory;

    public LinuxGameScanner(string? homeDirectory = null)
    {
        _homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
    }

    public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<DetectedGame>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(DetectedGame g)
        {
            if (!string.IsNullOrWhiteSpace(g.ExecutableName) && seen.Add(g.ExecutableName))
            {
                results.Add(g);
            }
        }

        // 1. Steam Linux libraries
        foreach (string steamAppsDir in ResolveSteamAppsDirectories(_homeDirectory))
        {
            foreach (DetectedGame g in ScanSteamAppsDirectory(steamAppsDir))
            {
                AddUnique(g);
            }
        }

        // 2. Lutris YAML game manifests
        string lutrisDir = Path.Combine(_homeDirectory, ".local", "share", "lutris", "games");
        if (Directory.Exists(lutrisDir))
        {
            foreach (string yml in Directory.EnumerateFiles(lutrisDir, "*.yml"))
            {
                DetectedGame? g = TryParseLutrisYaml(yml);
                if (g is not null) AddUnique(g);
            }
        }

        // 3. Heroic Games Launcher
        string heroicInstalled = Path.Combine(_homeDirectory, ".config", "heroic", "legendaryConfig", "legendary", "installed.json");
        if (File.Exists(heroicInstalled))
        {
            foreach (DetectedGame g in ParseHeroicInstalledJson(heroicInstalled))
            {
                AddUnique(g);
            }
        }

        // 4. XDG .desktop entries with Categories=Game
        string[] desktopDirs =
        [
            Path.Combine(_homeDirectory, ".local", "share", "applications"),
            "/usr/share/applications"
        ];
        foreach (string dir in desktopDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string desktopFile in Directory.EnumerateFiles(dir, "*.desktop"))
            {
                DetectedGame? g = TryParseGameDesktopEntry(desktopFile);
                if (g is not null) AddUnique(g);
            }
        }

        return Task.FromResult<IReadOnlyList<DetectedGame>>(results);
    }

    public static IReadOnlyList<string> ResolveSteamAppsDirectories(string homeDir)
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        string[] candidates =
        [
            Path.Combine(homeDir, ".local", "share", "Steam", "steamapps"),
            Path.Combine(homeDir, ".steam", "steam", "steamapps"),
            Path.Combine(homeDir, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps")
        ];

        foreach (string c in candidates)
        {
            if (Directory.Exists(c))
            {
                dirs.Add(c);
                string vdfPath = Path.Combine(c, "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    foreach (string extra in ParseLibraryFoldersVdf(File.ReadAllText(vdfPath)))
                    {
                        string sa = Path.Combine(extra, "steamapps");
                        if (Directory.Exists(sa)) dirs.Add(sa);
                    }
                }
            }
        }

        return dirs.ToArray();
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        var paths = new List<string>();
        foreach (Match m in VdfPathRegex().Matches(vdfContent))
        {
            string p = m.Groups[1].Value.Replace(@"\\", @"\");
            if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
        }
        return paths;
    }

    public static IReadOnlyList<DetectedGame> ScanSteamAppsDirectory(string steamAppsDir)
    {
        var list = new List<DetectedGame>();
        if (!Directory.Exists(steamAppsDir)) return list;

        foreach (string acf in Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf"))
        {
            try
            {
                string content = File.ReadAllText(acf);
                Match nameMatch = AcfNameRegex().Match(content);
                Match dirMatch = AcfInstallDirRegex().Match(content);
                if (!nameMatch.Success || !dirMatch.Success) continue;

                string name = nameMatch.Groups[1].Value.Trim();
                string installSubDir = dirMatch.Groups[1].Value.Trim();
                if (name.Contains("Proton", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Steamworks Common", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fullInstallDir = Path.Combine(steamAppsDir, "common", installSubDir);
                string exeName = installSubDir.Replace(' ', '_');
                list.Add(new DetectedGame(name, exeName, null, fullInstallDir, "Steam-Linux", IsValorant: false));
            }
            catch
            {
            }
        }

        return list;
    }

    public static DetectedGame? TryParseGameDesktopEntry(string desktopFilePath)
    {
        try
        {
            string[] lines = File.ReadAllLines(desktopFilePath);
            string? name = null;
            string? exec = null;
            bool isGame = false;

            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.StartsWith("Name=", StringComparison.Ordinal) && name is null)
                    name = line["Name=".Length..].Trim();
                else if (line.StartsWith("Exec=", StringComparison.Ordinal) && exec is null)
                    exec = line["Exec=".Length..].Trim();
                else if (line.StartsWith("Categories=", StringComparison.Ordinal) &&
                         line.Contains("Game", StringComparison.OrdinalIgnoreCase))
                    isGame = true;
            }

            if (!isGame || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exec))
            {
                return null;
            }

            string firstToken = exec.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].Trim('"');
            string exeName = Path.GetFileName(firstToken);
            if (string.IsNullOrWhiteSpace(exeName) || exeName is "env" or "flatpak" or "steam" or "xdg-open")
            {
                return null;
            }

            return new DetectedGame(name, exeName, firstToken, null, "XDG-Desktop", IsValorant: false);
        }
        catch
        {
            return null;
        }
    }

    private static DetectedGame? TryParseLutrisYaml(string ymlPath)
    {
        try
        {
            string name = Path.GetFileNameWithoutExtension(ymlPath);
            string? exe = null;
            foreach (string raw in File.ReadAllLines(ymlPath))
            {
                string line = raw.Trim();
                if (line.StartsWith("exe:", StringComparison.OrdinalIgnoreCase))
                {
                    exe = line[4..].Trim().Trim('"', '\'');
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(exe)) return null;
            return new DetectedGame(name, Path.GetFileName(exe), exe, Path.GetDirectoryName(exe), "Lutris", IsValorant: false);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<DetectedGame> ParseHeroicInstalledJson(string jsonPath)
    {
        var list = new List<DetectedGame>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                JsonElement val = prop.Value;
                string title = val.TryGetProperty("title", out JsonElement t) ? (t.GetString() ?? prop.Name) : prop.Name;
                string? exe = val.TryGetProperty("executable", out JsonElement e) ? e.GetString() : null;
                string? installPath = val.TryGetProperty("install_path", out JsonElement ip) ? ip.GetString() : null;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    list.Add(new DetectedGame(title, Path.GetFileName(exe), exe, installPath, "Heroic", IsValorant: false));
                }
            }
        }
        catch
        {
        }
        return list;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex("\"name\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AcfNameRegex();

    [GeneratedRegex("\"installdir\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AcfInstallDirRegex();
}
