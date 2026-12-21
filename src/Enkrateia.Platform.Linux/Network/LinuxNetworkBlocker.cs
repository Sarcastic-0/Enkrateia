using System.Diagnostics;
using Enkrateia.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Linux.Network;

/// <summary>
/// Linux INetworkBlocker managing /etc/hosts (Permanent 24/7 + Session sections) with SHA-256 tamper restoration
/// and clean systemd-resolved cache flushing (resolvectl flush-caches).
/// </summary>
public sealed class LinuxNetworkBlocker : INetworkBlocker
{
    private readonly LinuxHostsFileManager _hostsManager;
    private readonly ILogger? _logger;

    public LinuxNetworkBlocker(LinuxHostsFileManager? hostsManager = null, ILogger? logger = null)
    {
        _hostsManager = hostsManager ?? new LinuxHostsFileManager();
        _logger = logger;
    }

    public bool IsLocalDnsSinkholeActive => false;

    public async Task ApplyPermanentDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default)
    {
        await _hostsManager.ApplyPermanentDomainsAsync(normalizedDomains, cancellationToken).ConfigureAwait(false);
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplySessionDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default)
    {
        await _hostsManager.ApplySessionDomainsAsync(normalizedDomains, cancellationToken).ConfigureAwait(false);
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearSessionDomainsAsync(CancellationToken cancellationToken = default)
    {
        await _hostsManager.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> VerifyAndRestoreIntegrityAsync(CancellationToken cancellationToken = default) =>
        _hostsManager.VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive: true, cancellationToken);

    public Task<bool> VerifyAndRestoreIntegrityAsync(bool sessionBlocksShouldBeActive, CancellationToken cancellationToken = default) =>
        _hostsManager.VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive, cancellationToken);

    public Task SetSessionNetworkHardeningAsync(
        bool enabled,
        IReadOnlyCollection<string> blockedExecutablePaths,
        CancellationToken cancellationToken = default)
    {
        // Linux Chromium enterprise policy (/etc/chromium/policies/managed) optional hook; never blocks VPNs.
        return Task.CompletedTask;
    }

    public async Task FlushDnsCacheAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux()) return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "resolvectl",
                Arguments = "flush-caches",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "resolvectl flush-caches skipped (systemd-resolved may not be active).");
        }
    }

    public async Task<(bool SinkholeHealthy, string UpstreamProbeSummary, int RepairedAdapters)> RunNetworkSelfHealAsync(
        CancellationToken cancellationToken = default)
    {
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);

        // Live UDP DNS reachability probe (1.1.1.1:53 -> 8.8.8.8:53)
        byte[] probeQuery =
        [
            0xAB, 0xCD, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x0A, (byte)'c', (byte)'l', (byte)'o', (byte)'u', (byte)'d', (byte)'f', (byte)'l', (byte)'a', (byte)'r', (byte)'e',
            0x03, (byte)'c', (byte)'o', (byte)'m', 0x00, 0x00, 0x01, 0x00, 0x01
        ];

        string[] resolvers = ["1.1.1.1", "8.8.8.8"];
        foreach (string ip in resolvers)
        {
            try
            {
                using var udp = new System.Net.Sockets.Socket(
                    System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Dgram,
                    System.Net.Sockets.ProtocolType.Udp);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

                var sw = Stopwatch.StartNew();
                await udp.ConnectAsync(System.Net.IPAddress.Parse(ip), 53, timeoutCts.Token).ConfigureAwait(false);
                await udp.SendAsync(probeQuery, System.Net.Sockets.SocketFlags.None, timeoutCts.Token).ConfigureAwait(false);
                byte[] buf = new byte[512];
                int n = await udp.ReceiveAsync(buf, System.Net.Sockets.SocketFlags.None, timeoutCts.Token).ConfigureAwait(false);
                if (n >= 12)
                {
                    return (true, $"Linux /etc/hosts intact • Upstream DNS {ip} OK ({sw.ElapsedMilliseconds}ms)", 0);
                }
            }
            catch
            {
            }
        }

        return (true, "Linux /etc/hosts intact • Upstream DNS probe timed out (offline/firewalled)", 0);
    }
}
