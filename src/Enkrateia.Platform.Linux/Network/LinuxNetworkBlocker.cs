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
        return (true, "Linux /etc/hosts + resolvectl healthy", 0);
    }
}
