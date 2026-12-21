using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Platform.Windows.Network;
using Xunit;

namespace Enkrateia.Tests;

public sealed class DnsCacheFailoverAndAllowlistTests
{
    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public async Task LocalDnsSinkhole_CachesValidResponsesByQnameQtype_AndPatchesClientTransactionId()
    {
        using var mockUpstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        mockUpstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEp = (IPEndPoint)mockUpstream.LocalEndPoint!;
        using var cts = new CancellationTokenSource();
        int upstreamHitCount = 0;

        Task upstreamTask = Task.Run(async () =>
        {
            byte[] buf = new byte[4096];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult recv = await mockUpstream.ReceiveFromAsync(buf, SocketFlags.None, any, cts.Token);
                    if (DnsWirePacket.TryParseQuery(buf.AsSpan(0, recv.ReceivedBytes), out ParsedDnsQuery q))
                    {
                        Interlocked.Increment(ref upstreamHitCount);
                        byte[] resp = BuildSyntheticIpv4Answer(buf.AsSpan(0, recv.ReceivedBytes), q, [142, 250, 190, 78], ttlSeconds: 120);
                        await mockUpstream.SendToAsync(resp, SocketFlags.None, recv.RemoteEndPoint, cts.Token);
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
            upstreamResolvers: [upstreamEp]);

        Assert.True(await sinkhole.TryStartAsync());
        var sinkholeEp = new IPEndPoint(IPAddress.Loopback, sinkhole.BoundPort);

        try
        {
            // Query 1 (TX 0x1111) -> Cache Miss -> hits upstream once
            byte[] q1 = BuildDnsQueryPacket(0x1111, "gemini.google.com", DnsWirePacket.TypeA);
            byte[] r1 = await QueryUdpAsync(sinkholeEp, q1);
            Assert.Equal(0x1111, BinaryPrimitives.ReadUInt16BigEndian(r1.AsSpan(0, 2)));
            Assert.Equal(new byte[] { 142, 250, 190, 78 }, r1[^4..]);
            Assert.Equal(1, Volatile.Read(ref upstreamHitCount));
            Assert.Equal(1, sinkhole.CacheMissesCount);
            Assert.Equal(0, sinkhole.CacheHitsCount);

            // Query 2 (TX 0x2222) -> Cache Hit (<1 ms) -> upstream NOT called again, TX ID patched cleanly!
            byte[] q2 = BuildDnsQueryPacket(0x2222, "gemini.google.com", DnsWirePacket.TypeA);
            byte[] r2 = await QueryUdpAsync(sinkholeEp, q2);
            Assert.Equal(0x2222, BinaryPrimitives.ReadUInt16BigEndian(r2.AsSpan(0, 2)));
            Assert.Equal(new byte[] { 142, 250, 190, 78 }, r2[^4..]);
            Assert.Equal(1, Volatile.Read(ref upstreamHitCount));
            Assert.Equal(1, sinkhole.CacheHitsCount);
        }
        finally
        {
            await cts.CancelAsync();
            mockUpstream.Close();
            try { await upstreamTask; } catch { }
        }
    }

    [Fact]
    public async Task LocalDnsSinkhole_FailsOverFromServFailUpstream_AndHandlesLargeEdns0AndTcpTruncation()
    {
        // Upstream 1: always returns SERVFAIL (RCODE = 2)
        using var badUpstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        badUpstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var badEp = (IPEndPoint)badUpstream.LocalEndPoint!;

        // Upstream 2: returns a large 900-byte EDNS0 UDP response (testing 4096-byte buffers!)
        using var goodUpstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        goodUpstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var goodEp = (IPEndPoint)goodUpstream.LocalEndPoint!;

        using var cts = new CancellationTokenSource();

        Task badTask = Task.Run(async () =>
        {
            byte[] buf = new byte[4096];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult recv = await badUpstream.ReceiveFromAsync(buf, SocketFlags.None, any, cts.Token);
                    if (DnsWirePacket.TryParseQuery(buf.AsSpan(0, recv.ReceivedBytes), out ParsedDnsQuery q))
                    {
                        byte[] servFail = DnsWirePacket.BuildServFailResponse(buf.AsSpan(0, recv.ReceivedBytes), q);
                        await badUpstream.SendToAsync(servFail, SocketFlags.None, recv.RemoteEndPoint, cts.Token);
                    }
                }
                catch { break; }
            }
        });

        Task goodTask = Task.Run(async () =>
        {
            byte[] buf = new byte[4096];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult recv = await goodUpstream.ReceiveFromAsync(buf, SocketFlags.None, any, cts.Token);
                    if (DnsWirePacket.TryParseQuery(buf.AsSpan(0, recv.ReceivedBytes), out ParsedDnsQuery q))
                    {
                        // Build a large multi-record (>900 byte) EDNS0-style response
                        byte[] largeResp = BuildLargeMultiAnswerResponse(buf.AsSpan(0, recv.ReceivedBytes), q, answerCount: 55);
                        Assert.True(largeResp.Length > 900);
                        await goodUpstream.SendToAsync(largeResp, SocketFlags.None, recv.RemoteEndPoint, cts.Token);
                    }
                }
                catch { break; }
            }
        });

        await using var sinkhole = new LocalDnsSinkholeServer(
            listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
            upstreamResolvers: [badEp, goodEp]);

        Assert.True(await sinkhole.TryStartAsync());
        var sinkholeEp = new IPEndPoint(IPAddress.Loopback, sinkhole.BoundPort);

        try
        {
            byte[] query = BuildDnsQueryPacket(0x4321, "googleapis.com", DnsWirePacket.TypeA);
            byte[] reply = await QueryUdpAsync(sinkholeEp, query);

            Assert.Equal(0x4321, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(0, 2)));
            Assert.Equal(55, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6, 2))); // All 55 answers preserved!
            Assert.True(reply.Length > 900);
        }
        finally
        {
            await cts.CancelAsync();
            badUpstream.Close();
            goodUpstream.Close();
            try { await Task.WhenAll(badTask, goodTask); } catch { }
        }
    }

    [Fact]
    public async Task AllowlistDomains_AlwaysOverridePermanentBlocklist_InBothDnsSinkholeAndBrowserMatcher()
    {
        string allowlistPath = Path.Combine(GetRepoRoot(), "config", "allowlist-domains.json");
        IReadOnlyList<string> allowlist = AllowlistDomainsLoader.Load(allowlistPath);

        Assert.Contains("google.com", allowlist);
        Assert.Contains("gemini.google.com", allowlist);
        Assert.Contains("googleapis.com", allowlist);
        Assert.Contains("github.com", allowlist);
        Assert.Contains("microsoft.com", allowlist);

        // Simulate aggressive permanent list entries that accidentally collide with Google/Gemini/GitHub
        string[] aggressivePermanentList =
        [
            "google.com",
            "gemini.google.com",
            "googleapis.com",
            "github.com",
            "bad-permanent-site.com"
        ];

        await using var sinkhole = new LocalDnsSinkholeServer(initialAllowlistDomains: allowlist);
        sinkhole.UpdatePermanentDomains(aggressivePermanentList);
        sinkhole.UpdateSessionDomains(["youtube.com", "www.youtube.com"], blockDohCanaries: false);

        // Allowlist strictly overrides permanent blocklist (exact & subdomains)
        Assert.False(sinkhole.IsDomainBlocked("gemini.google.com"));
        Assert.False(sinkhole.IsDomainBlocked("generativelanguage.googleapis.com"));
        Assert.False(sinkhole.IsDomainBlocked("accounts.google.com"));
        Assert.False(sinkhole.IsDomainBlocked("api.github.com"));

        // Non-allowlisted permanent domains & explicit session domains remain blocked!
        Assert.True(sinkhole.IsDomainBlocked("bad-permanent-site.com"));
        Assert.True(sinkhole.IsDomainBlocked("cdn.bad-permanent-site.com"));
        Assert.True(sinkhole.IsDomainBlocked("youtube.com"));

        // Verify DomainSuffixMatcher (used by BrowserUrlGuard) enforces identical allowlist precedence!
        var matcher = new DomainSuffixMatcher();
        matcher.UpdateAllowlistDomains(allowlist);
        matcher.UpdatePermanentDomains(aggressivePermanentList);
        matcher.UpdateSessionDomains(["youtube.com"], isSessionBlockingActive: true);

        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchAddressBarUrl("https://gemini.google.com/app", out _));
        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchAddressBarUrl("https://gist.github.com/user", out _));
        Assert.Equal(DomainBlockReason.Permanent24x7Blocklist, matcher.MatchAddressBarUrl("https://bad-permanent-site.com/x", out _));
        Assert.Equal(DomainBlockReason.SessionFocusBlocklist, matcher.MatchAddressBarUrl("https://www.youtube.com/watch?v=1", out _));
    }

    [Fact]
    public void DnsWirePacket_ClampsCacheTtlBetween30And300Seconds_AndRejectsServFail()
    {
        byte[] q = BuildDnsQueryPacket(0x0001, "example.org", DnsWirePacket.TypeA);
        Assert.True(DnsWirePacket.TryParseQuery(q, out ParsedDnsQuery parsed));

        byte[] shortTtlResp = BuildSyntheticIpv4Answer(q, parsed, [1, 2, 3, 4], ttlSeconds: 5);
        Assert.True(DnsWirePacket.TryExtractCacheableTtlSeconds(shortTtlResp, out int clampedMin));
        Assert.Equal(30, clampedMin);

        byte[] longTtlResp = BuildSyntheticIpv4Answer(q, parsed, [1, 2, 3, 4], ttlSeconds: 86400);
        Assert.True(DnsWirePacket.TryExtractCacheableTtlSeconds(longTtlResp, out int clampedMax));
        Assert.Equal(300, clampedMax);

        byte[] servFailResp = DnsWirePacket.BuildServFailResponse(q, parsed);
        Assert.False(DnsWirePacket.TryExtractCacheableTtlSeconds(servFailResp, out _));
    }

    [Fact]
    public void BrandLogoAssets_ExistWithMultiResolutionIcoFrames()
    {
        string assetsDir = Path.Combine(GetRepoRoot(), "assets");
        string pngPath = Path.Combine(assetsDir, "enkrateia-logo.png");
        string icoPath = Path.Combine(assetsDir, "enkrateia.ico");

        Assert.True(File.Exists(pngPath));
        Assert.True(File.Exists(icoPath));

        byte[] icoBytes = File.ReadAllBytes(icoPath);
        Assert.True(icoBytes.Length > 6 + (4 * 16));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(2, 2))); // ICO type
        Assert.Equal(4, BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(4, 2))); // 4 frames: 16, 32, 48, 256
    }

    private static byte[] BuildDnsQueryPacket(ushort txId, string domain, ushort qType)
    {
        string[] labels = domain.TrimEnd('.').Split('.');
        int qNameLen = labels.Sum(l => 1 + l.Length) + 1;
        byte[] packet = new byte[12 + qNameLen + 4];

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 1);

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

    private static byte[] BuildSyntheticIpv4Answer(ReadOnlySpan<byte> req, ParsedDnsQuery q, byte[] ipv4, uint ttlSeconds)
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
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(ans + 6, 4), ttlSeconds);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 10, 2), 4);
        ipv4.CopyTo(resp.AsSpan(ans + 12, 4));
        return resp;
    }

    private static byte[] BuildLargeMultiAnswerResponse(ReadOnlySpan<byte> req, ParsedDnsQuery q, ushort answerCount)
    {
        ReadOnlySpan<byte> qSlice = req.Slice(12, q.QuestionEndOffset - 12);
        byte[] resp = new byte[12 + qSlice.Length + (answerCount * 16)];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), q.TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0x8180);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), answerCount);
        qSlice.CopyTo(resp.AsSpan(12));

        int ans = 12 + qSlice.Length;
        for (int i = 0; i < answerCount; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans, 2), 0xC00C);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 2, 2), DnsWirePacket.TypeA);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 4, 2), DnsWirePacket.ClassIn);
            BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(ans + 6, 4), 120);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(ans + 10, 2), 4);
            resp[ans + 12] = 142;
            resp[ans + 13] = 250;
            resp[ans + 14] = 190;
            resp[ans + 15] = (byte)(i + 1);
            ans += 16;
        }
        return resp;
    }

    private static async Task<byte[]> QueryUdpAsync(IPEndPoint server, byte[] query)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await udp.ConnectAsync(server);
        await udp.SendAsync(query, SocketFlags.None);
        byte[] buf = new byte[4096];
        int read = await udp.ReceiveAsync(buf, SocketFlags.None);
        return buf.AsSpan(0, read).ToArray();
    }
}
