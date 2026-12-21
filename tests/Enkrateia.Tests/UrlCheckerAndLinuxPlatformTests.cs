using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Platform.Linux.Games;
using Enkrateia.Platform.Linux.Ipc;
using Enkrateia.Platform.Linux.Network;
using Xunit;

namespace Enkrateia.Tests;

public sealed class UrlCheckerAndLinuxPlatformTests
{
    [Fact]
    public void DomainSuffixMatcher_LookupUrl_HandlesExactSubdomainAllowlistSessionAndNotFound()
    {
        var matcher = new DomainSuffixMatcher();
        matcher.UpdatePermanentDomains(["topcineema.co", "badsite.org", "ads.google.com"]);
        matcher.UpdateAllowlistDomains(["google.com", "github.com"]);
        matcher.UpdateSessionDomains(["youtube.com", "reddit.com"], isSessionBlockingActive: true);

        // 1. Raw URL with scheme & path -> matches Permanent 24/7 exact domain
        DomainLookupResult permExact = matcher.LookupUrl("https://topcineema.co/watch/123?hd=1");
        Assert.True(permExact.IsValidInput);
        Assert.True(permExact.IsBlocked);
        Assert.False(permExact.IsAllowlisted);
        Assert.Equal("topcineema.co", permExact.NormalizedDomain);
        Assert.Equal("topcineema.co", permExact.MatchedRule);
        Assert.Equal("Permanent24x7", permExact.Source);

        // 2. Subdomain of permanent domain -> matches parent rule
        DomainLookupResult permSub = matcher.LookupUrl("cdn.video.badsite.org");
        Assert.True(permSub.IsBlocked);
        Assert.Equal("badsite.org", permSub.MatchedRule);
        Assert.Equal("Permanent24x7", permSub.Source);

        // 3. Allowlist override takes precedence over Permanent blocklist
        DomainLookupResult allow = matcher.LookupUrl("https://ads.google.com/page");
        Assert.False(allow.IsBlocked);
        Assert.True(allow.IsAllowlisted);
        Assert.Equal("google.com", allow.MatchedRule);
        Assert.Equal("Allowlist", allow.Source);

        // 4. Active session domain match
        DomainLookupResult sess = matcher.LookupUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        Assert.True(sess.IsBlocked);
        Assert.Equal("youtube.com", sess.MatchedRule);
        Assert.Equal("Session", sess.Source);

        // 5. Not Found (not blocked by Enkrateia)
        DomainLookupResult notFound = matcher.LookupUrl("https://docs.python.org/3/");
        Assert.True(notFound.IsValidInput);
        Assert.False(notFound.IsBlocked);
        Assert.False(notFound.IsAllowlisted);
        Assert.Equal("NotFound", notFound.Source);
        Assert.Null(notFound.MatchedRule);
    }

    [Fact]
    public async Task LinuxHostsFileManager_PacksNineDomainsPerLine_SeparatesPermanentAndSession_AndRestoresTamper()
    {
        string tempHosts = Path.Combine(Path.GetTempPath(), "enkrateia_linux_hosts_" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(tempHosts, "127.0.0.1 localhost\n::1 localhost\n");
            var mgr = new LinuxHostsFileManager(tempHosts);

            string[] permDomains = Enumerable.Range(1, 10).Select(i => $"perm{i}.example").ToArray();
            await mgr.ApplyPermanentDomainsAsync(permDomains);
            await mgr.ApplySessionDomainsAsync(["youtube.com", "reddit.com"]);

            string content = await File.ReadAllTextAsync(tempHosts);
            Assert.Contains(LinuxHostsFileManager.PermanentStartMarker, content);
            Assert.Contains(LinuxHostsFileManager.SessionStartMarker, content);
            Assert.Contains("0.0.0.0 perm1.example perm2.example perm3.example perm4.example perm5.example perm6.example perm7.example perm8.example perm9.example", content);
            Assert.Contains("0.0.0.0 perm10.example", content);

            // Simulate user tampering by wiping the hosts file -> VerifyAndRestoreIntegrityAsync restores it!
            await File.WriteAllTextAsync(tempHosts, "127.0.0.1 localhost\n");
            Assert.True(await mgr.VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive: true));
            string restored = await File.ReadAllTextAsync(tempHosts);
            Assert.Contains(LinuxHostsFileManager.PermanentStartMarker, restored);
            Assert.Contains(LinuxHostsFileManager.SessionStartMarker, restored);

            // Returning to IDLE strips SESSION while preserving PERMANENT 24/7
            Assert.True(await mgr.VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive: false));
            string idleContent = await File.ReadAllTextAsync(tempHosts);
            Assert.Contains(LinuxHostsFileManager.PermanentStartMarker, idleContent);
            Assert.DoesNotContain(LinuxHostsFileManager.SessionStartMarker, idleContent);
        }
        finally
        {
            if (File.Exists(tempHosts)) File.Delete(tempHosts);
        }
    }

    [Fact]
    public void LinuxGameScanner_ParsesSteamVdfAcfAndXdgDesktopGameEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "enkrateia_linux_games_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string vdf = """
            "libraryfolders"
            {
              "0" { "path" "/home/maher/.local/share/Steam" }
              "1" { "path" "/mnt/games/SteamLibrary" }
            }
            """;
            IReadOnlyList<string> libs = LinuxGameScanner.ParseLibraryFoldersVdf(vdf);
            Assert.Equal(2, libs.Count);
            Assert.Contains("/mnt/games/SteamLibrary", libs);

            string acfPath = Path.Combine(tempDir, "appmanifest_730.acf");
            File.WriteAllText(acfPath, """
            "AppState"
            {
              "appid" "730"
              "name" "Counter-Strike 2"
              "installdir" "Counter-Strike Global Offensive"
            }
            """);
            IReadOnlyList<DetectedGame> steamGames = LinuxGameScanner.ScanSteamAppsDirectory(tempDir);
            Assert.Single(steamGames);
            Assert.Equal("Counter-Strike 2", steamGames[0].DisplayName);
            Assert.Equal("Steam-Linux", steamGames[0].PlatformSource);

            string desktopPath = Path.Combine(tempDir, "minecraft.desktop");
            File.WriteAllText(desktopPath, "[Desktop Entry]\nName=Minecraft Launcher\nExec=/usr/bin/minecraft-launcher %U\nCategories=Game;AdventureGame;\n");
            DetectedGame? desktopGame = LinuxGameScanner.TryParseGameDesktopEntry(desktopPath);
            Assert.NotNull(desktopGame);
            Assert.Equal("Minecraft Launcher", desktopGame!.DisplayName);
            Assert.Equal("minecraft-launcher", desktopGame.ExecutableName);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task UnixDomainSocketIpc_RoundTripsDomainLookupRequestAndResponse()
    {
        string sockPath = Path.Combine(Path.GetTempPath(), $"enk_ipc_{Guid.NewGuid():N}.sock");
        await using var server = new UnixDomainSocketIpcServer(
            (req, _) =>
            {
                var lookup = new DomainLookupResult(
                    IsValidInput: true,
                    NormalizedDomain: "topcineema.co",
                    IsBlocked: true,
                    IsAllowlisted: false,
                    MatchedRule: "topcineema.co",
                    Source: "Permanent24x7",
                    Message: "Blocked (Found in 24/7 Permanent Blocklist)");
                return Task.FromResult(new IpcResponseEnvelope(true, null, DomainLookup: lookup));
            },
            sockPath);

        server.Start();
        var client = new UnixDomainSocketIpcClient(sockPath);

        IpcResponseEnvelope resp = await client.SendAsync(
            new IpcRequestEnvelope(IpcCommandType.CheckDomainBlocked, RawDomainOrUrlToCheck: "https://topcineema.co/watch/123"));

        Assert.True(resp.Success);
        Assert.NotNull(resp.DomainLookup);
        Assert.True(resp.DomainLookup!.IsBlocked);
        Assert.Equal("topcineema.co", resp.DomainLookup.MatchedRule);
        Assert.Equal("Permanent24x7", resp.DomainLookup.Source);
    }
}
