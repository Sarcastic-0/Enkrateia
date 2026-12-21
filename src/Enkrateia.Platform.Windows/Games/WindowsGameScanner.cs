using System.Text.Json;
using System.Text.RegularExpressions;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Enkrateia.Platform.Windows.Games;

/// <summary>
/// Options allowing isolated filesystem roots for deterministic unit testing of Steam, Epic, and Riot game discovery.
/// </summary>
public sealed record GameScannerSearchRoots(
    string? SteamRootOverride = null,
    string? EpicManifestsDirOverride = null,
    string? RiotInstallsJsonOverride = null,
    bool IncludeSystemRegistryAndDefaultPaths = true);

/// <summary>
/// Auto-detects installed games and launchers on Windows across:
/// - Steam (steamapps\libraryfolders.vdf + appmanifest_*.acf)
/// - Epic Games (C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item)
/// - Riot Games / Valorant (C:\ProgramData\Riot Games\RiotClientInstalls.json)
/// - Common launchers (steam.exe, EpicGamesLauncher.exe, RiotClientServices.exe, Battle.net.exe, UbisoftConnect.exe, EADesktop.exe)
/// </summary>
public sealed class WindowsGameScanner : IGameScanner
{
    private static readonly Regex VdfKeyValueRegex = new(
        "\"(?<key>[^\"]+)\"\\s+\"(?<val>[^\"]*)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ExcludedHelperExeSubstrings =
    [
        "crashhandler", "crashreport", "unins", "redist", "dxsetup", "vcredist",
        "easyanticheat", "battleye", "beservice", "beclient", "cefprocess",
        "webhelper", "updater", "setup", "installer", "benchmark", "launcherprereq"
    ];

    private static readonly (string DisplayName, string ExeName, string[] CandidatePaths)[] CommonLaunchers =
    [
        ("Steam Launcher", "steam.exe", [
            @"C:\Program Files (x86)\Steam\steam.exe",
            @"C:\Program Files\Steam\steam.exe"
        ]),
        ("Epic Games Launcher", "EpicGamesLauncher.exe", [
            @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe",
            @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win32\EpicGamesLauncher.exe"
        ]),
        ("Riot Client", "RiotClientServices.exe", [
            @"C:\Riot Games\Riot Client\RiotClientServices.exe"
        ]),
        ("VALORANT", EnkrateiaPaths.ValorantExecutableName, [
            @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe"
        ]),
        ("Blizzard Battle.net", "Battle.net.exe", [
            @"C:\Program Files (x86)\Battle.net\Battle.net.exe"
        ]),
        ("Ubisoft Connect", "UbisoftConnect.exe", [
            @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\UbisoftConnect.exe"
        ]),
        ("EA App", "EADesktop.exe", [
            @"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe"
        ])
    ];

    private readonly GameScannerSearchRoots _roots;
    private readonly ILogger? _logger;

    public WindowsGameScanner(GameScannerSearchRoots? roots = null, ILogger? logger = null)
    {
        _roots = roots ?? new GameScannerSearchRoots();
        _logger = logger;
    }

    public async Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<DetectedGame>();

        await ScanSteamLibrariesAsync(results, cancellationToken).ConfigureAwait(false);
        await ScanEpicManifestsAsync(results, cancellationToken).ConfigureAwait(false);
        await ScanRiotInstallsAsync(results, cancellationToken).ConfigureAwait(false);

        if (_roots.IncludeSystemRegistryAndDefaultPaths)
        {
            ScanCommonLaunchers(results);
        }

        // Deduplicate by ExecutableName (preferring entries with concrete existing ExecutablePath)
        return results
            .GroupBy(g => g.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(g => !string.IsNullOrEmpty(g.ExecutablePath) && File.Exists(g.ExecutablePath))
                .ThenByDescending(g => !string.IsNullOrEmpty(g.ExecutablePath))
                .First())
            .OrderByDescending(g => g.IsValorant)
            .ThenBy(g => g.PlatformSource, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task ScanSteamLibrariesAsync(List<DetectedGame> results, CancellationToken token)
    {
        string? steamRoot = _roots.SteamRootOverride ?? ResolveSteamInstallPath();
        if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot))
        {
            return;
        }

        string steamExe = Path.Combine(steamRoot, "steam.exe");
        if (File.Exists(steamExe))
        {
            results.Add(new DetectedGame("Steam Launcher", "steam.exe", steamExe, steamRoot, "Steam", IsValorant: false));
        }

        var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamRoot };
        string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");

        if (File.Exists(vdfPath))
        {
            try
            {
                string vdfText = await File.ReadAllTextAsync(vdfPath, token).ConfigureAwait(false);
                foreach (string extractedPath in ParseSteamLibraryPathsFromVdf(vdfText))
                {
                    if (Directory.Exists(extractedPath))
                    {
                        libraryFolders.Add(extractedPath);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to parse Steam libraryfolders.vdf at {Path}.", vdfPath);
            }
        }

        foreach (string libraryRoot in libraryFolders)
        {
            token.ThrowIfCancellationRequested();
            string steamAppsDir = Path.Combine(libraryRoot, "steamapps");
            if (!Directory.Exists(steamAppsDir))
            {
                continue;
            }

            foreach (string acfFile in Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf"))
            {
                try
                {
                    string acfText = await File.ReadAllTextAsync(acfFile, token).ConfigureAwait(false);
                    Dictionary<string, string> fields = ParseFlatVdfKeyValues(acfText);

                    if (fields.TryGetValue("appid", out string? appId) && appId == "228980")
                    {
                        // Skip Steamworks Common Redistributables
                        continue;
                    }

                    if (!fields.TryGetValue("name", out string? gameName) ||
                        !fields.TryGetValue("installdir", out string? installDirName) ||
                        string.IsNullOrWhiteSpace(gameName) ||
                        string.IsNullOrWhiteSpace(installDirName))
                    {
                        continue;
                    }

                    string gameFolder = Path.Combine(steamAppsDir, "common", installDirName);
                    string? primaryExe = FindPrimaryGameExecutable(gameFolder);
                    if (primaryExe is not null)
                    {
                        string exeName = Path.GetFileName(primaryExe);
                        results.Add(new DetectedGame(
                            DisplayName: gameName,
                            ExecutableName: exeName,
                            ExecutablePath: primaryExe,
                            InstallDirectory: gameFolder,
                            PlatformSource: "Steam",
                            IsValorant: BlockedAppRule.IsValorantExecutable(exeName)));
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Skipping unreadable Steam manifest {File}.", acfFile);
                }
            }
        }
    }

    private async Task ScanEpicManifestsAsync(List<DetectedGame> results, CancellationToken token)
    {
        string manifestsDir = _roots.EpicManifestsDirOverride
            ?? @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";

        if (!Directory.Exists(manifestsDir))
        {
            return;
        }

        foreach (string itemFile in Directory.EnumerateFiles(manifestsDir, "*.item"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string json = await File.ReadAllTextAsync(itemFile, token).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;

                string? displayName = TryGetJsonString(root, "DisplayName");
                string? installLocation = TryGetJsonString(root, "InstallLocation");
                string? launchExecutable = TryGetJsonString(root, "LaunchExecutable");

                if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(launchExecutable))
                {
                    continue;
                }

                string exeName = Path.GetFileName(launchExecutable);
                string? fullExePath = !string.IsNullOrWhiteSpace(installLocation)
                    ? Path.GetFullPath(Path.Combine(installLocation, launchExecutable))
                    : null;

                results.Add(new DetectedGame(
                    DisplayName: displayName,
                    ExecutableName: exeName,
                    ExecutablePath: fullExePath,
                    InstallDirectory: installLocation,
                    PlatformSource: "Epic Games",
                    IsValorant: BlockedAppRule.IsValorantExecutable(exeName)));
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Skipping invalid Epic manifest {File}.", itemFile);
            }
        }
    }

    private async Task ScanRiotInstallsAsync(List<DetectedGame> results, CancellationToken token)
    {
        string riotJsonPath = _roots.RiotInstallsJsonOverride
            ?? @"C:\ProgramData\Riot Games\RiotClientInstalls.json";

        if (!File.Exists(riotJsonPath))
        {
            return;
        }

        try
        {
            string json = await File.ReadAllTextAsync(riotJsonPath, token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string? riotClientExe = TryGetJsonString(root, "rc_live") ?? TryGetJsonString(root, "rc_default");
            if (!string.IsNullOrWhiteSpace(riotClientExe))
            {
                string normalizedClient = Path.GetFullPath(riotClientExe);
                results.Add(new DetectedGame(
                    DisplayName: "Riot Client",
                    ExecutableName: Path.GetFileName(normalizedClient),
                    ExecutablePath: normalizedClient,
                    InstallDirectory: Path.GetDirectoryName(normalizedClient),
                    PlatformSource: "Riot Games",
                    IsValorant: false));
            }

            if (root.TryGetProperty("associated_client", out JsonElement assoc) && assoc.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in assoc.EnumerateObject())
                {
                    string gameRoot = Path.GetFullPath(prop.Name.Replace('/', Path.DirectorySeparatorChar));
                    if (gameRoot.Contains("VALORANT", StringComparison.OrdinalIgnoreCase))
                    {
                        string valShippingExe = Path.Combine(
                            gameRoot,
                            "ShooterGame",
                            "Binaries",
                            "Win64",
                            EnkrateiaPaths.ValorantExecutableName);

                        results.Add(new DetectedGame(
                            DisplayName: "VALORANT",
                            ExecutableName: EnkrateiaPaths.ValorantExecutableName,
                            ExecutablePath: valShippingExe,
                            InstallDirectory: gameRoot,
                            PlatformSource: "Riot Games",
                            IsValorant: true));
                    }
                    else
                    {
                        string? exe = FindPrimaryGameExecutable(gameRoot);
                        if (exe is not null)
                        {
                            string folderTitle = Path.GetFileName(gameRoot.TrimEnd(Path.DirectorySeparatorChar));
                            results.Add(new DetectedGame(
                                DisplayName: $"Riot Game ({folderTitle})",
                                ExecutableName: Path.GetFileName(exe),
                                ExecutablePath: exe,
                                InstallDirectory: gameRoot,
                                PlatformSource: "Riot Games",
                                IsValorant: BlockedAppRule.IsValorantExecutable(exe)));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to parse RiotClientInstalls.json at {Path}.", riotJsonPath);
        }
    }

    private static void ScanCommonLaunchers(List<DetectedGame> results)
    {
        foreach ((string displayName, string exeName, string[] candidates) in CommonLaunchers)
        {
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    results.Add(new DetectedGame(
                        DisplayName: displayName,
                        ExecutableName: exeName,
                        ExecutablePath: candidate,
                        InstallDirectory: Path.GetDirectoryName(candidate),
                        PlatformSource: "Detected Launcher",
                        IsValorant: BlockedAppRule.IsValorantExecutable(exeName)));
                    break;
                }
            }
        }
    }

    public static IReadOnlyList<string> ParseSteamLibraryPathsFromVdf(string vdfContent)
    {
        var paths = new List<string>();
        foreach (Match match in VdfKeyValueRegex.Matches(vdfContent))
        {
            string key = match.Groups["key"].Value;
            if (string.Equals(key, "path", StringComparison.OrdinalIgnoreCase) || int.TryParse(key, out _))
            {
                string rawVal = match.Groups["val"].Value.Replace(@"\\", @"\");
                if (rawVal.Contains(@":\", StringComparison.Ordinal) || rawVal.StartsWith('/'))
                {
                    paths.Add(rawVal);
                }
            }
        }
        return paths;
    }

    public static Dictionary<string, string> ParseFlatVdfKeyValues(string vdfContent)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in VdfKeyValueRegex.Matches(vdfContent))
        {
            string key = match.Groups["key"].Value;
            string val = match.Groups["val"].Value.Replace(@"\\", @"\");
            dict.TryAdd(key, val);
        }
        return dict;
    }

    private static string? FindPrimaryGameExecutable(string gameDirectory)
    {
        if (!Directory.Exists(gameDirectory))
        {
            return null;
        }

        try
        {
            var candidates = new List<FileInfo>();
            EnumerateExecutablesLimitedDepth(new DirectoryInfo(gameDirectory), currentDepth: 0, maxDepth: 3, candidates);

            FileInfo? best = candidates
                .Where(f => !IsExcludedHelperExecutable(f.Name))
                .OrderByDescending(f => f.Length)
                .FirstOrDefault();

            return best?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static void EnumerateExecutablesLimitedDepth(
        DirectoryInfo dir,
        int currentDepth,
        int maxDepth,
        List<FileInfo> results)
    {
        try
        {
            results.AddRange(dir.GetFiles("*.exe"));
            if (currentDepth >= maxDepth)
            {
                return;
            }

            foreach (DirectoryInfo sub in dir.GetDirectories())
            {
                EnumerateExecutablesLimitedDepth(sub, currentDepth + 1, maxDepth, results);
            }
        }
        catch
        {
        }
    }

    private static bool IsExcludedHelperExecutable(string exeFileName)
    {
        foreach (string excluded in ExcludedHelperExeSubstrings)
        {
            if (exeFileName.Contains(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return !IfeoAndWatchdogFriendlyCheck(exeFileName);
    }

    private static bool IfeoAndWatchdogFriendlyCheck(string exeFileName) =>
        Blocking.IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget(exeFileName);

    private static string? ResolveSteamInstallPath()
    {
        try
        {
            using RegistryKey? hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (hkcu?.GetValue("SteamPath") is string userPath && !string.IsNullOrWhiteSpace(userPath))
            {
                return Path.GetFullPath(userPath.Replace('/', Path.DirectorySeparatorChar));
            }

            using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (hklm?.GetValue("InstallPath") is string machinePath && !string.IsNullOrWhiteSpace(machinePath))
            {
                return Path.GetFullPath(machinePath);
            }
        }
        catch
        {
        }

        const string defaultPath = @"C:\Program Files (x86)\Steam";
        return Directory.Exists(defaultPath) ? defaultPath : null;
    }

    private static string? TryGetJsonString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
