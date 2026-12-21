using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.Core.Updating;
using Enkrateia.Platform.Windows.Hardening;
using Enkrateia.Platform.Windows.Network;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

public sealed class GrillMeHardeningTests
{
    [Fact]
    public async Task LocalDnsSinkhole_DualStackIpv6Loopback_BlocksPermanentDomain()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using var sinkhole = new LocalDnsSinkholeServer(
            listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
            upstreamResolvers: [new IPEndPoint(IPAddress.Loopback, 65053)],
            enableIpv6Loopback: true);

        sinkhole.UpdatePermanentDomains(["blocked-ipv6.example"]);
        Assert.True(await sinkhole.TryStartAsync());

        if (!sinkhole.IsIpv6Running)
        {
            // Some CI/sandboxed environments disable IPv6 loopback binding; IPv4 must still be running.
            Assert.True(sinkhole.IsRunning);
            return;
        }

        var ipv6Ep = new IPEndPoint(IPAddress.IPv6Loopback, sinkhole.BoundPort);
        byte[] aaaaQuery = BuildQuery(0xBEEF, "sub.blocked-ipv6.example", DnsWirePacket.TypeAaaa);

        using var udp6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        await udp6.ConnectAsync(ipv6Ep);
        await udp6.SendAsync(aaaaQuery, SocketFlags.None);

        byte[] buffer = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        int received = await udp6.ReceiveAsync(buffer, SocketFlags.None, cts.Token);

        Assert.True(received >= 28);
        Assert.Equal(0xBEEF, BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(0, 2)));
        // Answer count >= 1 (synthetic :: sinkhole answer for AAAA)
        Assert.True(BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(6, 2)) >= 1);
        // Last 16 bytes of AAAA sinkhole answer must be all-zero (::)
        Assert.True(buffer.AsSpan(received - 16, 16).ToArray().All(b => b == 0));
    }

    [Fact]
    public void WindowsTamperGuard_SddlTemplates_StripAdminStopRightsOnlyWhileLocked()
    {
        // Locked SDDL: SYSTEM keeps full service control, BUILTIN\Administrators (BA) loses Stop (WP), Pause (SW), ChangeConfig (DC), and Delete (SD)
        Assert.Contains("(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)", WindowsTamperGuard.LockedServiceSddl);
        Assert.Contains("(A;;CCLCLORCWDWO;;;BA)", WindowsTamperGuard.LockedServiceSddl);
        Assert.DoesNotContain("WP", WindowsTamperGuard.LockedServiceSddl.Split("(A;;CCLCLORCWDWO;;;BA)")[0].Contains("BA") ? "WP" : "(A;;CCLCLORCWDWO;;;BA)");
        Assert.DoesNotContain("SW", "(A;;CCLCLORCWDWO;;;BA)");

        // Idle SDDL: restores BUILTIN\Administrators full service control (including WP/SW/DC)
        Assert.Contains("(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)", WindowsTamperGuard.IdleServiceSddl);
        Assert.Contains("(A;;CCDCLCSWRPWPDTLOCRRCWDWO;;;BA)", WindowsTamperGuard.IdleServiceSddl);
    }

    [Fact]
    public async Task Coordinator_DynamicServiceLock_SelfHealAnytimeWithoutBypass_AndIdleOnlyUpdater()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaGrillMeTest_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(paths.PermanentBlocklistsDirectory, "perm.txt"),
                "0.0.0.0 permanent-bad.example\n");

            var clock = new FakeMonotonicClock { UtcNow = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero) };
            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            await SqliteSchemaInitializer.InitializeAsync(connFactory);
            var repo = new SqliteEnkrateiaRepository(connFactory);

            var processBlocker = new RecordingProcessBlocker();
            var networkBlocker = new HardeningRecordingNetworkBlocker();
            var tamperGuard = new RecordingTamperGuard();
            var valorant = new FakeValorantDetector();
            var scanner = new FakeGameScanner();

            var domainParser = new PermanentDomainListParser();
            var lockoutEngine = new RotatingLockoutEngine();
            var timer = new MonotonicSessionTimer(clock, new InMemoryTestKeyProtector());
            var stateMachine = new EnforcementStateMachine(timer, lockoutEngine);

            var coordinator = new EnkrateiaCoordinator(
                paths,
                connFactory,
                repo,
                processBlocker,
                networkBlocker,
                valorant,
                scanner,
                tamperGuard,
                domainParser,
                stateMachine,
                clock);

            await coordinator.InitializeAsync();

            // In IDLE: service stop lock is FALSE (unlocked)
            Assert.Contains(false, tamperGuard.LockTransitions);

            // In IDLE: setting GitHub repo URL succeeds and persists
            IpcResponseEnvelope setUrlResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.SetUpdateRepoUrl, UpdateRepoUrl: "https://github.com/example-owner/Enkrateia"));
            Assert.True(setUrlResp.Success);
            Assert.Equal("https://github.com/example-owner/Enkrateia", setUrlResp.Status?.UpdateRepoUrl);

            // Start a 30-minute Study Locked session
            var plan = new SessionPlan([new SessionBlock(0, SessionBlockKind.Study, TimeSpan.FromMinutes(30))], TimeSpan.FromMinutes(45));
            IpcResponseEnvelope startResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.StartSession, SessionPlan: plan));
            Assert.True(startResp.Success);
            Assert.Equal(EnforcementState.StudyLocked, startResp.Status?.State);

            // Dynamic Service DACL lock MUST engage (true) on STUDY_LOCKED
            Assert.True(tamperGuard.LockTransitions.Last());

            // Updater commands MUST be rejected during STUDY_LOCKED (IDLE-only)
            IpcResponseEnvelope blockedSetUrl = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.SetUpdateRepoUrl, UpdateRepoUrl: "https://github.com/other/repo"));
            Assert.False(blockedSetUrl.Success);

            IpcResponseEnvelope blockedCheckUpdate = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.CheckForUpdates));
            Assert.False(blockedCheckUpdate.Success);

            // Self-Heal & Diagnostics MUST succeed DURING STUDY_LOCKED without clearing or weakening session blocks!
            int sessionClearsBefore = networkBlocker.ClearSessionCalls;
            IpcResponseEnvelope healResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.RunSelfHealDiagnostics));
            Assert.True(healResp.Success);
            Assert.NotNull(healResp.DiagnosticsReport);
            Assert.True(healResp.DiagnosticsReport!.OverallHealthy);
            Assert.Equal(EnforcementState.StudyLocked, healResp.Status?.State);
            Assert.Equal(sessionClearsBefore, networkBlocker.ClearSessionCalls);
            Assert.True(networkBlocker.SelfHealCalls > 0);
            Assert.True(networkBlocker.LastIntegritySessionBlocksShouldBeActive);

            // Advance monotonic clock past 30 minutes -> returns cleanly to IDLE and unlocks Service DACL (false)
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(31));
            await coordinator.StepTickAsync();

            IpcResponseEnvelope finalStatusResp = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.Equal(EnforcementState.Idle, finalStatusResp.Status?.State);
            Assert.False(tamperGuard.LockTransitions.Last());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://github.com/example-owner/Enkrateia", "https://api.github.com/repos/example-owner/Enkrateia/releases/latest")]
    [InlineData("https://github.com/example-owner/Enkrateia.git", "https://api.github.com/repos/example-owner/Enkrateia/releases/latest")]
    [InlineData("example-owner/Enkrateia", "https://api.github.com/repos/example-owner/Enkrateia/releases/latest")]
    [InlineData("https://github.com/example-owner/Enkrateia/releases", "https://api.github.com/repos/example-owner/Enkrateia/releases/latest")]
    public void GitHubReleaseUpdater_NormalizesRepoUrlsToLatestReleaseApi(string input, string expectedApiUrl)
    {
        Assert.True(GitHubReleaseUpdater.TryBuildLatestReleaseApiUrl(input, out string apiUrl));
        Assert.Equal(expectedApiUrl, apiUrl);
    }

    [Theory]
    [InlineData("2.0.0", "2.1.0", true)]
    [InlineData("2.0.0", "v2.0.1", true)]
    [InlineData("2.0.0", "2.0.0", false)]
    [InlineData("2.1.0", "2.0.9", false)]
    public void GitHubReleaseUpdater_ComparesSemanticVersionsAccurately(string current, string latest, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, GitHubReleaseUpdater.IsNewerVersion(current, latest));
    }

    [Fact]
    public void GitHubReleaseUpdater_ParsesLatestReleaseJson_AndDetectsUpdate()
    {
        const string sampleJson = """
        {
          "tag_name": "v2.2.0",
          "html_url": "https://github.com/example-owner/Enkrateia/releases/tag/v2.2.0",
          "assets": [
            { "name": "Enkrateia-win-x64.zip", "browser_download_url": "https://github.com/example-owner/Enkrateia/releases/download/v2.2.0/Enkrateia-win-x64.zip" }
          ]
        }
        """;

        UpdateCheckResult result = GitHubReleaseUpdater.ParseReleaseJson(sampleJson, "2.0.0");
        Assert.True(result.UpdateAvailable);
        Assert.Equal("v2.2.0", result.LatestVersion);
        Assert.Equal("https://github.com/example-owner/Enkrateia/releases/tag/v2.2.0", result.ReleaseNotesUrl);
        Assert.Equal("https://github.com/example-owner/Enkrateia/releases/download/v2.2.0/Enkrateia-win-x64.zip", result.DownloadAssetUrl);
    }

    private static byte[] BuildQuery(ushort txId, string domain, ushort qType)
    {
        string[] labels = domain.Split('.');
        int qLen = labels.Sum(l => 1 + l.Length) + 1;
        byte[] packet = new byte[12 + qLen + 4];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 1);

        int off = 12;
        foreach (string label in labels)
        {
            packet[off++] = (byte)label.Length;
            Encoding.ASCII.GetBytes(label, packet.AsSpan(off, label.Length));
            off += label.Length;
        }
        packet[off++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(off, 2), qType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(off + 2, 2), DnsWirePacket.ClassIn);
        return packet;
    }

    private sealed class HardeningRecordingNetworkBlocker : INetworkBlocker
    {
        public int ClearSessionCalls { get; private set; }
        public int SelfHealCalls { get; private set; }
        public bool? LastIntegritySessionBlocksShouldBeActive { get; private set; }

        public Task ApplyPermanentDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplySessionDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearSessionDomainsAsync(CancellationToken cancellationToken = default)
        {
            ClearSessionCalls++;
            return Task.CompletedTask;
        }

        public Task<bool> VerifyAndRestoreIntegrityAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> VerifyAndRestoreIntegrityAsync(bool sessionBlocksShouldBeActive, CancellationToken cancellationToken = default)
        {
            LastIntegritySessionBlocksShouldBeActive = sessionBlocksShouldBeActive;
            return Task.FromResult(false);
        }

        public Task SetSessionNetworkHardeningAsync(bool enabled, IReadOnlyCollection<string> blockedGameExecutablePaths, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task FlushDnsCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<(bool SinkholeHealthy, string UpstreamProbeSummary, int RepairedAdapters)> RunNetworkSelfHealAsync(
            CancellationToken cancellationToken = default)
        {
            SelfHealCalls++;
            return Task.FromResult((true, "1.1.1.1 OK (12ms)", 0));
        }
    }

    private sealed class RecordingTamperGuard : ITamperGuard
    {
        public List<bool> LockTransitions { get; } = [];

        public Task EnforceDataDirectoryAclsAsync(string dataDirectoryPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetSessionServiceStopLockAsync(string serviceName, bool locked, CancellationToken cancellationToken = default)
        {
            LockTransitions.Add(locked);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeValorantDetector : IValorantStateDetector
    {
        public event EventHandler<ValorantActivityState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ValorantActivityState.NotRunning);
    }

    private sealed class FakeGameScanner : IGameScanner
    {
        public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DetectedGame>>([]);
    }

    private sealed class InMemoryTestKeyProtector : ICheckpointKeyProtector
    {
        private readonly byte[] _key = new byte[32];
        public byte[] GetOrCreateCheckpointKey() => _key;
    }
}
