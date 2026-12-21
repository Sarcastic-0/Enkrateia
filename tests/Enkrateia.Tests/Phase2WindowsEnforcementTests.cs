using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Platform.Windows.Blocking;
using Enkrateia.Platform.Windows.Network;
using Microsoft.Win32;
using Xunit;

namespace Enkrateia.Tests;

public sealed class Phase2WindowsEnforcementTests
{
    [Fact]
    public async Task RealStevenBlack152kList_LoadsIntoLocalDnsSinkhole_BlocksUdpAndTcp_AndForwardsAllowedDomains()
    {
        string repoPermanentDir = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "blocklists", "permanent"));
        Assert.True(Directory.Exists(repoPermanentDir), $"Expected permanent folder at {repoPermanentDir}");

        var parser = new PermanentDomainListParser();
        DomainParseResult parsed = await parser.ParseDirectoryAsync(repoPermanentDir);

        // StevenBlack porn hosts list has >150,000 unique domains; apex+www expansion brings it above 150k
        Assert.True(parsed.Domains.Count > 150_000, $"Expected >150,000 domains, got {parsed.Domains.Count:N0}");
        Assert.True(parsed.ExceedsRecommendedHostsThreshold);
        Assert.DoesNotContain("localhost", parsed.Domains);
        Assert.DoesNotContain("0.0.0.0", parsed.Domains);

        string sampleBlockedDomain = parsed.Domains[parsed.Domains.Count / 2];

        // Spin up a tiny loopback mock upstream UDP DNS server so forwarding is verified 100% offline in sandbox!
        using var mockUpstreamUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        mockUpstreamUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEndpoint = (IPEndPoint)mockUpstreamUdp.LocalEndPoint!;
        using var upstreamCts = new CancellationTokenSource();

        Task upstreamTask = Task.Run(async () =>
        {
            byte[] buf = new byte[512];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!upstreamCts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult recv = await mockUpstreamUdp.ReceiveFromAsync(buf, SocketFlags.None, any, upstreamCts.Token);
                    if (DnsWirePacket.TryParseQuery(buf.AsSpan(0, recv.ReceivedBytes), out ParsedDnsQuery q))
                    {
                        // Synthesize a valid upstream A response returning 93.184.216.34
                        byte[] resp = BuildSyntheticIpv4Answer(buf.AsSpan(0, recv.ReceivedBytes), q, new byte[] { 93, 184, 216, 34 });
                        await mockUpstreamUdp.SendToAsync(resp, SocketFlags.None, recv.RemoteEndPoint, upstreamCts.Token);
                    }
                }
                catch
                {
                    break;
                }
            }
        });

        await using var sinkhole = new LocalDnsSinkholeServer(
            listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
            upstreamResolvers: [upstreamEndpoint]);

        sinkhole.UpdatePermanentDomains(parsed.Domains);
        sinkhole.UpdateSessionDomains(["youtube.com", "www.youtube.com"], blockDohCanaries: true);

        Assert.True(await sinkhole.TryStartAsync());
        var sinkholeEndPoint = new IPEndPoint(IPAddress.Loopback, sinkhole.BoundPort);

        try
        {
            // 1. Blocked permanent domain over UDP (Type A) -> 0.0.0.0
            byte[] blockedUdpQuery = BuildDnsQueryPacket(0x1234, sampleBlockedDomain, DnsWirePacket.TypeA);
            byte[] blockedUdpReply = await QueryUdpAsync(sinkholeEndPoint, blockedUdpQuery);
            Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(blockedUdpReply.AsSpan(0, 2)));
            Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(blockedUdpReply.AsSpan(6, 2))); // ANCOUNT = 1
            Assert.Equal(new byte[] { 0, 0, 0, 0 }, blockedUdpReply[^4..]);

            // 2. Subdomain of session-blocked domain over TCP (Type AAAA) -> :: (16 zero bytes)
            byte[] blockedTcpQuery = BuildDnsQueryPacket(0x5678, "studio.sub.youtube.com", DnsWirePacket.TypeAaaa);
            byte[] blockedTcpReply = await QueryTcpAsync(sinkholeEndPoint, blockedTcpQuery);
            Assert.Equal(0x5678, BinaryPrimitives.ReadUInt16BigEndian(blockedTcpReply.AsSpan(0, 2)));
            Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(blockedTcpReply.AsSpan(6, 2)));
            Assert.Equal(new byte[16], blockedTcpReply[^16..]);

            // 3. Firefox DoH canary & HTTPS record (Type 65) -> NXDOMAIN (RCODE = 3)
            byte[] canaryQuery = BuildDnsQueryPacket(0x9ABC, LocalDnsSinkholeServer.FirefoxDohCanaryDomain, qType: 65);
            byte[] canaryReply = await QueryUdpAsync(sinkholeEndPoint, canaryQuery);
            ushort canaryFlags = BinaryPrimitives.ReadUInt16BigEndian(canaryReply.AsSpan(2, 2));
            Assert.Equal(3, canaryFlags & 0x000F); // RCODE 3 = NXDOMAIN

            // 4. Allowed study domain -> forwarded cleanly to upstream resolver -> 93.184.216.34
            byte[] allowedQuery = BuildDnsQueryPacket(0xDEF0, "learn.microsoft.com", DnsWirePacket.TypeA);
            byte[] allowedReply = await QueryUdpAsync(sinkholeEndPoint, allowedQuery);
            Assert.Equal(0xDEF0, BinaryPrimitives.ReadUInt16BigEndian(allowedReply.AsSpan(0, 2)));
            Assert.Equal(new byte[] { 93, 184, 216, 34 }, allowedReply[^4..]);
        }
        finally
        {
            await upstreamCts.CancelAsync();
            mockUpstreamUdp.Close();
            try { await upstreamTask; } catch { }
        }
    }

    [Fact]
    public async Task HostsFileManager_PacksNineDomainsPerLine_IsolatesSections_AndRestoresOnTamper()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EnkrateiaHostsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string hostsPath = Path.Combine(tempDir, "hosts");

        try
        {
            await File.WriteAllTextAsync(hostsPath, "# Custom user entry\r\n127.0.0.1 dev.internal.local\r\n");

            var manager = new HostsFileManager(hostsPath);
            await manager.SetPermanentSectionAsync(["perm1.com", "www.perm1.com"]);

            string[] twentySessionDomains = Enumerable.Range(1, 20).Select(i => $"social-{i:D2}.com").ToArray();
            await manager.SetSessionSectionAsync(twentySessionDomains);

            string content = await File.ReadAllTextAsync(hostsPath);
            Assert.Contains("127.0.0.1 dev.internal.local", content);
            Assert.Contains(HostsFileManager.PermanentStartMarker, content);
            Assert.Contains(HostsFileManager.SessionStartMarker, content);

            // 20 session domains packed at max 9 per line -> 3 lines (9 + 9 + 2)
            string[] lines = content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            int sessionZeroLines = lines
                .SkipWhile(l => l != HostsFileManager.SessionStartMarker)
                .TakeWhile(l => l != HostsFileManager.SessionEndMarker)
                .Count(l => l.StartsWith("0.0.0.0 ", StringComparison.Ordinal));
            Assert.Equal(3, sessionZeroLines);

            // Verify SHA-256 watchdog passes when untouched
            Assert.True(await manager.VerifyAndRestoreIntegrityAsync());

            // Simulate user tampering with hosts file manually during STUDY_LOCKED
            await File.WriteAllTextAsync(hostsPath, "127.0.0.1 dev.internal.local\r\n# I deleted Enkrateia!\r\n");
            Assert.False(await manager.VerifyAndRestoreIntegrityAsync());

            // Verify Enkrateia sections were immediately restored while keeping user lines!
            string restored = await File.ReadAllTextAsync(hostsPath);
            Assert.Contains("127.0.0.1 dev.internal.local", restored);
            Assert.Contains("social-20.com", restored);
            Assert.Contains("perm1.com", restored);

            // Clean session recovery at 00:00:00 removes ONLY SESSION section, preserving PERMANENT & user lines!
            await manager.ClearSessionSectionAsync();
            string afterSessionEnd = await File.ReadAllTextAsync(hostsPath);
            Assert.DoesNotContain(HostsFileManager.SessionStartMarker, afterSessionEnd);
            Assert.DoesNotContain("social-01.com", afterSessionEnd);
            Assert.Contains(HostsFileManager.PermanentStartMarker, afterSessionEnd);
            Assert.Contains("perm1.com", afterSessionEnd);
            Assert.Contains("127.0.0.1 dev.internal.local", afterSessionEnd);

            // Regression check: if stale ENKRATEIA SESSION block is ever present in IDLE/DOPAMINE_BREAK,
            // the 10s watchdog (allowSessionSection: false) MUST strip it and NEVER restore it!
            await File.AppendAllTextAsync(
                hostsPath,
                $"\r\n{HostsFileManager.SessionStartMarker}\r\n0.0.0.0 youtube.com reddit.com x.com twitch.tv tiktok.com\r\n{HostsFileManager.SessionEndMarker}\r\n");

            Assert.False(await manager.VerifyAndRestoreIntegrityAsync(allowSessionSection: false));
            string afterWatchdogInIdle = await File.ReadAllTextAsync(hostsPath);
            Assert.DoesNotContain(HostsFileManager.SessionStartMarker, afterWatchdogInIdle);
            Assert.DoesNotContain("youtube.com", afterWatchdogInIdle);
            Assert.Contains(HostsFileManager.PermanentStartMarker, afterWatchdogInIdle);
            Assert.Contains("perm1.com", afterWatchdogInIdle);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task IfeoProcessBlocker_ProtectsSystemAndVanguardBinaries_AndPreservesForeignIfeoKeys()
    {
        Assert.False(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("explorer.exe"));
        Assert.False(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("svchost.exe"));
        Assert.False(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("taskmgr.exe"));
        Assert.False(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("vgc.exe")); // Riot Vanguard service protected!
        Assert.False(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("Enkrateia.UI.exe"));
        Assert.True(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("steam.exe"));
        Assert.True(IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget("VALORANT-Win64-Shipping.exe"));

        string testSubKey = @"Software\EnkrateiaTests_IFEO_" + Guid.NewGuid().ToString("N");
        try
        {
            // Seed a pre-existing developer IFEO key NOT created by Enkrateia
            using (RegistryKey baseKey = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            using (RegistryKey foreignKey = baseKey.CreateSubKey("customdev.exe", writable: true))
            {
                foreignKey.SetValue("Debugger", "vsjitdebugger.exe");
            }

            await using var blocker = new IfeoAndWatchdogProcessBlocker(
                blockedStubExePath: @"C:\Program Files\Enkrateia\Enkrateia.BlockedStub.exe",
                rootHive: Registry.CurrentUser,
                ifeoBaseSubKeyPath: testSubKey);

            await blocker.ApplyLaunchBlocksAsync(["steam.exe", "Discord.exe", "explorer.exe", "customdev.exe"]);

            using (RegistryKey baseKey = Registry.CurrentUser.OpenSubKey(testSubKey)!)
            {
                Assert.Null(baseKey.OpenSubKey("explorer.exe")); // Protected OS binary never blocked
                Assert.Equal("vsjitdebugger.exe", baseKey.OpenSubKey("customdev.exe")!.GetValue("Debugger"));
                Assert.NotNull(baseKey.OpenSubKey("steam.exe")!.GetValue("Debugger"));
                Assert.Equal(1, baseKey.OpenSubKey("steam.exe")!.GetValue(IfeoAndWatchdogProcessBlocker.ManagedMarkerValueName));
            }

            // Clean recovery removes Enkrateia-managed keys while keeping foreign developer keys intact!
            await blocker.ClearAllLaunchBlocksAsync();

            using (RegistryKey baseKey = Registry.CurrentUser.OpenSubKey(testSubKey)!)
            {
                Assert.Null(baseKey.OpenSubKey("steam.exe"));
                Assert.Null(baseKey.OpenSubKey("Discord.exe"));
                Assert.Equal("vsjitdebugger.exe", baseKey.OpenSubKey("customdev.exe")!.GetValue("Debugger"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    private static byte[] BuildDnsQueryPacket(ushort txId, string domain, ushort qType)
    {
        string[] labels = domain.TrimEnd('.').Split('.');
        int qNameLen = labels.Sum(l => 1 + l.Length) + 1;
        byte[] packet = new byte[12 + qNameLen + 4];

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0100); // RD=1
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 1);      // QDCOUNT=1

        int offset = 12;
        foreach (string label in labels)
        {
            packet[offset++] = (byte)label.Length;
            Encoding.ASCII.GetBytes(label, packet.AsSpan(offset, label.Length));
            offset += label.Length;
        }
        packet[offset++] = 0;

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset, 2), qType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(offset + 2, 2), DnsWirePacket.ClassIn);
        return packet;
    }

    private static byte[] BuildSyntheticIpv4Answer(ReadOnlySpan<byte> req, ParsedDnsQuery q, byte[] ipv4)
    {
        ReadOnlySpan<byte> qSlice = req.Slice(12, q.QuestionEndOffset - 12);
        byte[] resp = new byte[12 + qSlice.Length + 16];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), q.TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0x8180);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), 1);
        qSlice.CopyTo(resp.AsSpan(12));

        int ans = 12 + qSlice.Length;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans, 2), 0xC00C);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 2, 2), DnsWirePacket.TypeA);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 4, 2), DnsWirePacket.ClassIn);
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(ans + 6, 4), 60);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 10, 2), 4);
        ipv4.CopyTo(resp.AsSpan(ans + 12, 4));
        return resp;
    }

    private static async Task<byte[]> QueryUdpAsync(IPEndPoint server, byte[] query)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await udp.ConnectAsync(server);
        await udp.SendAsync(query, SocketFlags.None);
        byte[] buf = new byte[1024];
        int read = await udp.ReceiveAsync(buf, SocketFlags.None);
        return buf.AsSpan(0, read).ToArray();
    }

    private static async Task<byte[]> QueryTcpAsync(IPEndPoint server, byte[] query)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(server.Address, server.Port);
        await using NetworkStream stream = tcp.GetStream();

        byte[] framed = new byte[2 + query.Length];
        BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(0, 2), (ushort)query.Length);
        query.CopyTo(framed.AsSpan(2));
        await stream.WriteAsync(framed);

        byte[] lenBuf = new byte[2];
        await stream.ReadExactlyAsync(lenBuf);
        ushort len = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
        byte[] payload = new byte[len];
        await stream.ReadExactlyAsync(payload);
        return payload;
    }
}
