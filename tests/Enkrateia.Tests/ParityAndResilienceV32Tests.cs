using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Enkrateia.Core.Updating;
using Enkrateia.Platform.Windows.Network;
using Xunit;

namespace Enkrateia.Tests;

public sealed class ParityAndResilienceV32Tests
{
    [Fact]
    public void DormancyStateTracker_TriggersOnBootAndWallClockSleepJump_OnlyInIdle()
    {
        var tracker = new DormancyStateTracker { DormancyThresholdMinutes = 45 };
        DateTimeOffset now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        // Boot/login trigger: ignored during active session, fires in IDLE
        Assert.False(tracker.EvaluateStartupTrigger(EnforcementState.StudyLocked));
        Assert.True(tracker.EvaluateStartupTrigger(EnforcementState.Idle));
        Assert.Equal(DormancyPhase.GatePending, tracker.CurrentPhase);

        tracker.ConfirmSessionModeSelected();
        Assert.Equal(DormancyPhase.Active, tracker.CurrentPhase);

        // Wall-clock vs monotonic sleep jump (e.g., Linux suspend for 50m while monotonic only ticked 1s)
        DormancyTickResult sleepLocked = tracker.EvaluateSampleWithWallJump(
            TimeSpan.Zero,
            wallClockElapsedSinceLastTick: TimeSpan.FromMinutes(50),
            monotonicElapsedSinceLastTick: TimeSpan.FromSeconds(1),
            EnforcementState.StudyLocked,
            now.AddMinutes(50));
        Assert.False(sleepLocked.ShouldShowWakeUpGate);

        DormancyTickResult sleepIdle = tracker.EvaluateSampleWithWallJump(
            TimeSpan.Zero,
            wallClockElapsedSinceLastTick: TimeSpan.FromMinutes(50),
            monotonicElapsedSinceLastTick: TimeSpan.FromSeconds(1),
            EnforcementState.Idle,
            now.AddMinutes(100));
        Assert.True(sleepIdle.ShouldShowWakeUpGate);
        Assert.Equal(DormancyPhase.GatePending, sleepIdle.Phase);

        // Disabled (0m) never triggers on boot
        tracker.DormancyThresholdMinutes = 0;
        Assert.False(tracker.EvaluateStartupTrigger(EnforcementState.Idle));
    }

    [Fact]
    public void GitHubReleaseUpdater_SelectsPlatformSpecificReleaseAsset_WindowsZipVsLinuxTarGz()
    {
        const string multiPlatformReleaseJson = """
        {
          "tag_name": "v3.3.0",
          "html_url": "https://github.com/Sarcastic-0/Enkrateia/releases/tag/v3.3.0",
          "assets": [
            { "name": "Enkrateia-v3.3.0-win-x64.zip", "browser_download_url": "https://example.com/Enkrateia-v3.3.0-win-x64.zip" },
            { "name": "Enkrateia-v3.3.0-linux-x64.tar.gz", "browser_download_url": "https://example.com/Enkrateia-v3.3.0-linux-x64.tar.gz" }
          ]
        }
        """;

        UpdateCheckResult win = GitHubReleaseUpdater.ParseReleaseJson(multiPlatformReleaseJson, "3.2.0", isLinux: false);
        Assert.True(win.UpdateAvailable);
        Assert.Equal("https://example.com/Enkrateia-v3.3.0-win-x64.zip", win.DownloadAssetUrl);

        UpdateCheckResult linux = GitHubReleaseUpdater.ParseReleaseJson(multiPlatformReleaseJson, "3.2.0", isLinux: true);
        Assert.True(linux.UpdateAvailable);
        Assert.Equal("https://example.com/Enkrateia-v3.3.0-linux-x64.tar.gz", linux.DownloadAssetUrl);
    }

    [Fact]
    public async Task LocalDnsSinkhole_ParallelUpstreamRace_ResolvesFastEvenWhenPrimaryIsDead()
    {
        // Primary upstream: blackhole socket that never replies
        using var deadPrimary = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        deadPrimary.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var deadEp = (IPEndPoint)deadPrimary.LocalEndPoint!;

        // Secondary upstream: responds immediately
        using var fastSecondary = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        fastSecondary.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var fastEp = (IPEndPoint)fastSecondary.LocalEndPoint!;

        using var cts = new CancellationTokenSource();
        Task responder = Task.Run(async () =>
        {
            byte[] buf = new byte[4096];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult r = await fastSecondary.ReceiveFromAsync(buf, SocketFlags.None, any, cts.Token);
                    if (DnsWirePacket.TryParseQuery(buf.AsSpan(0, r.ReceivedBytes), out ParsedDnsQuery q))
                    {
                        byte[] ans = DnsWirePacket.BuildBlockedResponse(buf.AsSpan(0, r.ReceivedBytes), q);
                        await fastSecondary.SendToAsync(ans, SocketFlags.None, r.RemoteEndPoint, cts.Token);
                    }
                }
                catch { break; }
            }
        });

        await using var sinkhole = new LocalDnsSinkholeServer(
            listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
            upstreamResolvers: [deadEp, fastEp],
            enableIpv6Loopback: false);

        Assert.True(await sinkhole.TryStartAsync());
        try
        {
            byte[] query = BuildAQuery(0x4242, "fast-race.example");
            var sw = Stopwatch.StartNew();
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, sinkhole.BoundPort));
            await client.SendAsync(query, SocketFlags.None);

            byte[] resp = new byte[4096];
            using var recvCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            int n = await client.ReceiveAsync(resp, SocketFlags.None, recvCts.Token);
            sw.Stop();

            Assert.True(n >= 12);
            Assert.Equal(0x4242, BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(0, 2)));
            // Parallel race resolves in well under the 3000ms timeout!
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast parallel race (<1500ms), got {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            await cts.CancelAsync();
            fastSecondary.Close();
            try { await responder; } catch { }
        }
    }

    private static byte[] BuildAQuery(ushort txId, string domain)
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
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(off, 2), DnsWirePacket.TypeA);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(off + 2, 2), DnsWirePacket.ClassIn);
        return packet;
    }
}
