using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Models;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Platform.Windows.Network;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

public sealed class SelfMaintenanceTests
{
    [Theory]
    [InlineData(1, 23, false)]
    [InlineData(1, 25, true)]
    [InlineData(7, 167, false)]
    [InlineData(7, 169, true)]
    [InlineData(14, 335, false)]
    [InlineData(14, 337, true)]
    [InlineData(30, 719, false)]
    [InlineData(30, 721, true)]
    [InlineData(0, 9999, false)] // Manual Only (Off) is never automatically due
    public void SelfMaintenanceService_CalculatesDueDatesAcrossAllIntervals(
        int intervalDays,
        int hoursElapsed,
        bool expectedDue)
    {
        DateTimeOffset lastRun = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? nextRun = intervalDays > 0 ? lastRun.AddDays(intervalDays) : null;
        var status = new MaintenanceStatusDto(intervalDays, lastRun, nextRun, null);

        Assert.Equal(expectedDue, SelfMaintenanceService.IsMaintenanceDue(status, lastRun.AddHours(hoursElapsed)));
    }

    [Fact]
    public async Task SelfMaintenanceService_DefersDuringStudyLocked_PrunesAndCompactsInIdle_AndPreservesProtectedAssets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaMaintTest_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            var clock = new FakeMonotonicClock { UtcNow = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero) };
            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            await SqliteSchemaInitializer.InitializeAsync(connFactory);
            var repo = new SqliteEnkrateiaRepository(connFactory);
            var processBlocker = new RecordingProcessBlocker();
            var networkBlocker = new RecordingNetworkBlocker();

            // Seed protected files that MUST NEVER be deleted
            string permanentFile = Path.Combine(paths.PermanentBlocklistsDirectory, "stevenblack-permanent.txt");
            string allowlistFile = paths.AllowlistDomainsConfigPath;
            string dnsBackupFile = Path.Combine(paths.RootDataDirectory, "original-dns-backup.json");
            await File.WriteAllTextAsync(permanentFile, "0.0.0.0 bad-site.com\n");
            await File.WriteAllTextAsync(allowlistFile, "{\"domains\":[\"google.com\"]}");
            await File.WriteAllTextAsync(dnsBackupFile, "{\"Adapters\":[]}");

            // Seed old cleanable .log & .tmp files (45 days old)
            string logsDir = Path.Combine(paths.RootDataDirectory, "logs");
            Directory.CreateDirectory(logsDir);
            string oldLogFile = Path.Combine(logsDir, "old-service.log");
            string oldTmpFile = Path.Combine(paths.RootDataDirectory, "stale.tmp");
            await File.WriteAllTextAsync(oldLogFile, "old log");
            await File.WriteAllTextAsync(oldTmpFile, "old temp");
            File.SetLastWriteTimeUtc(oldLogFile, clock.UtcNow.AddDays(-45).UtcDateTime);
            File.SetLastWriteTimeUtc(oldTmpFile, clock.UtcNow.AddDays(-45).UtcDateTime);

            // Seed SQLite rows: 2 old blocked attempts (>90d), 1 recent blocked attempt, 8 permanent snapshots, recent usage
            await repo.RecordBlockedAttemptsAsync("2026-08-01", [new BlockedAttemptDelta("old1.com", "SessionUrl"), new BlockedAttemptDelta("old2.com", "SessionUrl")], clock.UtcNow.AddDays(-140));
            await repo.RecordBlockedAttemptsAsync("2026-12-15", [new BlockedAttemptDelta("recent.com", "SessionUrl")], clock.UtcNow.AddDays(-5));
            await repo.AddDailyAppUsageBatchAsync("2026-12-19", [("Code.exe", "VS Code", "Study", 3600)]);
            for (int i = 0; i < 8; i++)
            {
                await repo.RecordPermanentListSnapshotAsync(new DomainParseResult(["a.com"], 1, 1, 0, $"HASH{i}", false, null));
            }

            var service = new SelfMaintenanceService(paths, repo, processBlocker, networkBlocker, clock);
            MaintenanceStatusDto initial = await service.LoadOrInitializeSettingsAsync();

            // Default interval MUST be 30 days (Monthly — Recommended)
            Assert.Equal(30, initial.IntervalDays);
            Assert.NotNull(initial.LastMaintenanceUtc);
            Assert.Equal(initial.LastMaintenanceUtc.Value.AddDays(30), initial.NextScheduledMaintenanceUtc);

            // Advance 31 days -> maintenance is now due, but MUST defer during STUDY_LOCKED!
            clock.AdvanceMonotonic(TimeSpan.FromDays(31));
            Assert.Null(await service.TryRunScheduledMaintenanceIfDueAsync(EnforcementState.StudyLocked));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunCleanupNowAsync(EnforcementState.StudyLocked));

            // Return to IDLE -> scheduled cleanup executes automatically!
            MaintenanceRunReport? report = await service.TryRunScheduledMaintenanceIfDueAsync(EnforcementState.Idle);
            Assert.NotNull(report);
            Assert.Equal(2, report!.PrunedBlockedAttemptRows);
            Assert.Equal(3, report.PrunedPermanentSnapshotRows); // 8 - 5 kept = 3 pruned
            Assert.Equal(2, report.DeletedOldTempOrLogFiles);
            Assert.True(report.DatabaseCompacted);
            Assert.True(report.OsHygieneVerified);

            // Old temp/log files deleted, while ALL protected assets & recent usage remain 100% intact!
            Assert.False(File.Exists(oldLogFile));
            Assert.False(File.Exists(oldTmpFile));
            Assert.True(File.Exists(permanentFile));
            Assert.True(File.Exists(allowlistFile));
            Assert.True(File.Exists(dnsBackupFile));

            UsageAnalyticsSummary analytics = await repo.GetUsageAnalyticsAsync(30, new DateOnly(2026, 12, 20));
            Assert.Equal(3600, analytics.StudySeconds);
            Assert.Equal(1, analytics.BlockedDistractionAttempts); // Recent attempt preserved!
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LocalDnsSinkhole_EvictExpiredCacheEntries_RemovesOnlyExpiredItems()
    {
        using var mockUpstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        mockUpstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEp = (IPEndPoint)mockUpstream.LocalEndPoint!;
        using var cts = new CancellationTokenSource();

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
                        byte[] resp = BuildShortTtlAnswer(buf.AsSpan(0, recv.ReceivedBytes), q, ttlSeconds: 30);
                        await mockUpstream.SendToAsync(resp, SocketFlags.None, recv.RemoteEndPoint, cts.Token);
                    }
                }
                catch { break; }
            }
        });

        await using var sinkhole = new LocalDnsSinkholeServer(
            listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
            upstreamResolvers: [upstreamEp]);

        Assert.True(await sinkhole.TryStartAsync());
        var sinkholeEp = new IPEndPoint(IPAddress.Loopback, sinkhole.BoundPort);

        try
        {
            byte[] query = BuildQuery(0x7777, "docs.microsoft.com");
            using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                await udp.ConnectAsync(sinkholeEp);
                await udp.SendAsync(query, SocketFlags.None);
                byte[] buf = new byte[4096];
                _ = await udp.ReceiveAsync(buf, SocketFlags.None);
            }

            Assert.Equal(1, sinkhole.CacheEntryCount);
            long now = Environment.TickCount64;

            // 5 seconds later: still valid -> 0 evicted
            Assert.Equal(0, sinkhole.EvictExpiredCacheEntries(now + 5_000));
            Assert.Equal(1, sinkhole.CacheEntryCount);

            // 35 seconds later (> 30s TTL): expired -> 1 evicted
            Assert.Equal(1, sinkhole.EvictExpiredCacheEntries(now + 35_000));
            Assert.Equal(0, sinkhole.CacheEntryCount);
        }
        finally
        {
            await cts.CancelAsync();
            mockUpstream.Close();
            try { await upstreamTask; } catch { }
        }
    }

    private static byte[] BuildQuery(ushort txId, string domain)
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

    private static byte[] BuildShortTtlAnswer(ReadOnlySpan<byte> req, ParsedDnsQuery q, uint ttlSeconds)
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
        resp[ans + 12] = 20; resp[ans + 13] = 70; resp[ans + 14] = 246; resp[ans + 15] = 20;
        return resp;
    }
}
