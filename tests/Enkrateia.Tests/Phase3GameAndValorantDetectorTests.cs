using System.Text;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Models;
using Enkrateia.Platform.Windows.Games;
using Xunit;

namespace Enkrateia.Tests;

public sealed class Phase3GameAndValorantDetectorTests
{
    [Fact]
    public async Task WindowsGameScanner_DetectsSteamEpicAndRiotValorant_AndSkipsRedistributablesAndCrashHandlers()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaGameScanTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Mock Steam root + external Steam library via libraryfolders.vdf
            string steamRoot = Path.Combine(tempRoot, "Steam");
            string steamLibrary2 = Path.Combine(tempRoot, "SteamLibraryD");
            Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
            Directory.CreateDirectory(Path.Combine(steamLibrary2, "steamapps", "common", "EldenRing", "Game"));

            await File.WriteAllBytesAsync(Path.Combine(steamRoot, "steam.exe"), new byte[1024]);
            string escapedLib2 = steamLibrary2.Replace(@"\", @"\\");
            await File.WriteAllTextAsync(
                Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
                $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{steamRoot.Replace(@"\", @"\\")}}"
                    }
                    "1"
                    {
                        "path" "{{escapedLib2}}"
                    }
                }
                """);

            // Steamworks Common Redistributables (appid 228980) -> MUST be ignored
            await File.WriteAllTextAsync(
                Path.Combine(steamRoot, "steamapps", "appmanifest_228980.acf"),
                """
                "AppState"
                {
                    "appid" "228980"
                    "name" "Steamworks Common Redistributables"
                    "installdir" "Steamworks Shared"
                }
                """);

            // Elden Ring in secondary Steam library with both crash handler (smaller/excluded) and main game exe
            await File.WriteAllTextAsync(
                Path.Combine(steamLibrary2, "steamapps", "appmanifest_1245620.acf"),
                """
                "AppState"
                {
                    "appid" "1245620"
                    "name" "ELDEN RING"
                    "installdir" "EldenRing"
                }
                """);

            await File.WriteAllBytesAsync(
                Path.Combine(steamLibrary2, "steamapps", "common", "EldenRing", "Game", "UnityCrashHandler64.exe"),
                new byte[8192]);
            await File.WriteAllBytesAsync(
                Path.Combine(steamLibrary2, "steamapps", "common", "EldenRing", "Game", "eldenring.exe"),
                new byte[4096]);

            // 2. Mock Epic Games *.item manifest
            string epicManifestsDir = Path.Combine(tempRoot, "EpicManifests");
            string rocketLeagueDir = Path.Combine(tempRoot, "EpicGames", "rocketleague");
            Directory.CreateDirectory(epicManifestsDir);
            Directory.CreateDirectory(Path.Combine(rocketLeagueDir, "Binaries", "Win64"));
            await File.WriteAllBytesAsync(Path.Combine(rocketLeagueDir, "Binaries", "Win64", "RocketLeague.exe"), new byte[2048]);

            await File.WriteAllTextAsync(
                Path.Combine(epicManifestsDir, "rocketleague.item"),
                $$"""
                {
                    "FormatVersion": 0,
                    "DisplayName": "Rocket League",
                    "InstallLocation": "{{rocketLeagueDir.Replace(@"\", @"\\")}}",
                    "LaunchExecutable": "Binaries/Win64/RocketLeague.exe"
                }
                """);

            // 3. Mock Riot Games RiotClientInstalls.json with Valorant
            string riotDir = Path.Combine(tempRoot, "Riot Games");
            string valLiveDir = Path.Combine(riotDir, "VALORANT", "live");
            Directory.CreateDirectory(Path.Combine(riotDir, "Riot Client"));
            Directory.CreateDirectory(Path.Combine(valLiveDir, "ShooterGame", "Binaries", "Win64"));

            string riotClientExe = Path.Combine(riotDir, "Riot Client", "RiotClientServices.exe");
            string valShippingExe = Path.Combine(valLiveDir, "ShooterGame", "Binaries", "Win64", EnkrateiaPaths.ValorantExecutableName);
            await File.WriteAllBytesAsync(riotClientExe, new byte[1024]);
            await File.WriteAllBytesAsync(valShippingExe, new byte[2048]);

            string riotInstallsJson = Path.Combine(tempRoot, "RiotClientInstalls.json");
            await File.WriteAllTextAsync(
                riotInstallsJson,
                $$"""
                {
                    "associated_client": {
                        "{{valLiveDir.Replace(@"\", "/")}}/": "{{riotClientExe.Replace(@"\", "/")}}"
                    },
                    "rc_default": "{{riotClientExe.Replace(@"\", "/")}}",
                    "rc_live": "{{riotClientExe.Replace(@"\", "/")}}"
                }
                """);

            var scanner = new WindowsGameScanner(new GameScannerSearchRoots(
                SteamRootOverride: steamRoot,
                EpicManifestsDirOverride: epicManifestsDir,
                RiotInstallsJsonOverride: riotInstallsJson,
                IncludeSystemRegistryAndDefaultPaths: false));

            IReadOnlyList<DetectedGame> games = await scanner.ScanInstalledGamesAsync();

            Assert.Contains(games, g => g.ExecutableName == "steam.exe" && g.PlatformSource == "Steam");
            Assert.Contains(games, g => g.DisplayName == "ELDEN RING" && g.ExecutableName == "eldenring.exe");
            Assert.DoesNotContain(games, g => g.ExecutableName.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(games, g => g.DisplayName.Contains("Redistributables", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(games, g => g.DisplayName == "Rocket League" && g.ExecutableName == "RocketLeague.exe" && g.PlatformSource == "Epic Games");
            Assert.Contains(games, g => g.ExecutableName == "RiotClientServices.exe" && g.PlatformSource == "Riot Games");

            DetectedGame valorant = Assert.Single(games, g => g.IsValorant);
            Assert.Equal(EnkrateiaPaths.ValorantExecutableName, valorant.ExecutableName);
            Assert.Equal("Riot Games", valorant.PlatformSource);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task PassiveValorantStateDetector_TailsSharedShooterGameLog_TransitionsCleanly_AndSupportsUdpFallback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EnkrateiaValorantLogTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string mockLogPath = Path.Combine(tempDir, "ShooterGame.log");
        string repoConfigPath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "config", "valorant-patterns.json"));

        IReadOnlyList<int> fakePids = Array.Empty<int>();
        int simulatedUdpSockets = 0;
        var observedEvents = new List<ValorantActivityState>();

        try
        {
            var detector = new PassiveValorantStateDetector(
                patternConfigJsonPath: repoConfigPath,
                explicitLogFilePath: mockLogPath,
                valorantPidProvider: () => fakePids,
                udpSocketCountOverride: _ => simulatedUdpSockets);

            detector.StateChanged += (_, state) => observedEvents.Add(state);

            // 1. Valorant not running -> NotRunning
            Assert.Equal(ValorantActivityState.NotRunning, await detector.GetCurrentStateAsync());

            // 2. Process running BEFORE log file exists -> falls back to passive UDP socket heuristic!
            fakePids = [4242];
            simulatedUdpSockets = 0;
            Assert.Equal(ValorantActivityState.LobbyOrMenu, await detector.GetCurrentStateAsync());

            simulatedUdpSockets = 2;
            Assert.Equal(ValorantActivityState.InMatch, await detector.GetCurrentStateAsync());

            // 3. Hold ShooterGame.log open with an active game writer stream (verifying FileShare.ReadWrite passive tailing!)
            await using (var gameWriterStream = new FileStream(mockLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            await using (var writer = new StreamWriter(gameWriterStream, new UTF8Encoding(false)) { AutoFlush = true })
            {
                await writer.WriteLineAsync("[2026.12.19-22.00.01:100][  1]LogInit: Valorant client initialized");
                await writer.WriteLineAsync("[2026.12.19-22.00.05:250][ 12]TransitionToState MAIN_MENU");
                Assert.Equal(ValorantActivityState.LobbyOrMenu, await detector.GetCurrentStateAsync());

                // Queue into a match -> MapLoaded / InProgress
                await writer.WriteLineAsync("[2026.12.19-22.03.10:500][410]LoadingScreen: Map:/Game/Maps/Ascent/Ascent");
                await writer.WriteLineAsync("[2026.12.19-22.03.40:000][512]LogGameState: Match State Changed from WaitingToStart to InProgress");
                Assert.Equal(ValorantActivityState.InMatch, await detector.GetCurrentStateAsync());

                // Match finishes and returns to lobby/frontend -> instant LobbyOrMenu transition!
                await writer.WriteLineAsync("[2026.12.19-22.38.12:900][999]LogGameState: Match State Changed from InProgress to WaitingPostMatch");
                await writer.WriteLineAsync("[2026.12.19-22.38.19:100][1004]Returning to frontend");
                Assert.Equal(ValorantActivityState.LobbyOrMenu, await detector.GetCurrentStateAsync());
            }

            // 4. Also exercise real Win32 iphlpapi.dll GetExtendedUdpTable passive P/Invoke against current test runner PID
            int udpCount = PassiveValorantStateDetector.CountValorantUdpSocketsPassively(
                [Environment.ProcessId],
                excludedLocalOrWellKnownPorts: [53, 5353]);
            Assert.True(udpCount >= 0);

            Assert.Contains(ValorantActivityState.InMatch, observedEvents);
            Assert.Contains(ValorantActivityState.LobbyOrMenu, observedEvents);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
