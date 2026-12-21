using System.Net.NetworkInformation;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.DomainParsing;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// Dual-layer Windows INetworkBlocker combining:
/// 1. LocalDnsSinkholeServer (127.0.0.1:53 UDP+TCP) backed by a zero-lock FrozenSet for 150,000+ permanent domains
///    with automatic WindowsDnsAdapterManager original-DNS backup, NetworkAddressChanged + 30s re-binding, and safe restoration.
/// 2. HostsFileManager (9 domains per 0.0.0.0 line + SHA-256 watchdog) for session blocklists (and &lt;= 50,000 permanent fallback).
/// 3. FirewallAndDohManager (Chrome/Edge/Brave DnsOverHttpsMode=off + capped URLBlocklist + Firefox canary NXDOMAIN + outbound game Firewall rules).
/// </summary>
public sealed class WindowsCompositeNetworkBlocker : INetworkBlocker, IAsyncDisposable
{
    private readonly LocalDnsSinkholeServer _dnsSinkhole;
    private readonly WindowsDnsAdapterManager _dnsAdapterManager;
    private readonly HostsFileManager _hostsManager;
    private readonly FirewallAndDohManager _firewallAndDoh;
    private readonly bool _manageSystemAdapterDns;
    private readonly ILogger? _logger;

    private bool _sinkholeBoundToAdapters;
    private bool _networkWatchersStarted;
    private CancellationTokenSource? _rebindLoopCts;
    private Task? _rebindLoopTask;
    private int _networkChangeRebindQueued;

    public WindowsCompositeNetworkBlocker(
        LocalDnsSinkholeServer dnsSinkhole,
        WindowsDnsAdapterManager dnsAdapterManager,
        HostsFileManager hostsManager,
        FirewallAndDohManager firewallAndDoh,
        bool manageSystemAdapterDns = true,
        ILogger? logger = null)
    {
        _dnsSinkhole = dnsSinkhole ?? throw new ArgumentNullException(nameof(dnsSinkhole));
        _dnsAdapterManager = dnsAdapterManager ?? throw new ArgumentNullException(nameof(dnsAdapterManager));
        _hostsManager = hostsManager ?? throw new ArgumentNullException(nameof(hostsManager));
        _firewallAndDoh = firewallAndDoh ?? throw new ArgumentNullException(nameof(firewallAndDoh));
        _manageSystemAdapterDns = manageSystemAdapterDns;
        _logger = logger;
    }

    public bool IsLocalDnsSinkholeActive => _dnsSinkhole.IsRunning;

    public async Task ApplyPermanentDomainsAsync(
        IReadOnlyCollection<string> normalizedDomains,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedDomains);

        _dnsSinkhole.UpdatePermanentDomains(normalizedDomains);
        _firewallAndDoh.ApplyPermanentDohPolicy(); // 24/7 DoH off (keeps VPNs/proxies untouched)
        bool sinkholeRunning = await _dnsSinkhole.TryStartAsync(cancellationToken).ConfigureAwait(false);

        if (sinkholeRunning && _manageSystemAdapterDns)
        {
            (bool anyBound, _) = await _dnsAdapterManager
                .EnsureActiveAdaptersBoundToLocalSinkholeAsync(cancellationToken)
                .ConfigureAwait(false);
            _sinkholeBoundToAdapters = anyBound;

            // Feed saved original ISP/router DNS servers into sinkhole failover list (after 1.1.1.1 & 8.8.8.8)
            IReadOnlyList<System.Net.IPAddress> originalIspDns = await _dnsAdapterManager
                .GetSavedOriginalIpv4DnsServersAsync(cancellationToken)
                .ConfigureAwait(false);
            if (originalIspDns.Count > 0)
            {
                _dnsSinkhole.SetFallbackIspUpstreamResolvers(originalIspDns);
            }

            StartAdapterRebindWatchersIfNeeded();
        }

        bool exceedsHostsThreshold = normalizedDomains.Count > PermanentDomainListParser.RecommendedHostsDomainThreshold;

        if (exceedsHostsThreshold && sinkholeRunning && (!_manageSystemAdapterDns || _sinkholeBoundToAdapters))
        {
            // Keep Windows Dnscache ultra-fast: offload the 152,400+ permanent domains to the 127.0.0.1:53 sinkhole
            // and place only the Firefox DoH canary + diagnostic banner inside the PERMANENT hosts section!
            string note = $"Enforced via Enkrateia Local DNS Sinkhole (127.0.0.1:{_dnsSinkhole.BoundPort}) — {normalizedDomains.Count:N0} permanent domains active 24/7.";
            await _hostsManager.SetPermanentSectionAsync(
                [LocalDnsSinkholeServer.FirefoxDohCanaryDomain],
                noteComment: note,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // <= 50,000 domains (or unprivileged fallback where port 53 / adapter DNS could not bind):
            // pack 9 domains per 0.0.0.0 line directly in hosts
            await _hostsManager.SetPermanentSectionAsync(
                normalizedDomains,
                noteComment: $"{normalizedDomains.Count:N0} permanent 24/7 domains",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplySessionDomainsAsync(
        IReadOnlyCollection<string> normalizedDomains,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedDomains);

        // Enforce session domains in BOTH the in-memory DNS sinkhole, the # >>> ENKRATEIA SESSION <<< hosts section,
        // and the capped Chromium URLBlocklist pre-filter (executes before VPN/proxy tunnels without blocking VPNs!)
        _dnsSinkhole.UpdateSessionDomains(normalizedDomains, blockDohCanaries: true);
        _firewallAndDoh.ApplySessionUrlBlocklist(normalizedDomains);

        var sessionWithCanary = new List<string>(normalizedDomains.Count + 1);
        sessionWithCanary.AddRange(normalizedDomains);
        sessionWithCanary.Add(LocalDnsSinkholeServer.FirefoxDohCanaryDomain);

        await _hostsManager.SetSessionSectionAsync(sessionWithCanary, cancellationToken).ConfigureAwait(false);
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearSessionDomainsAsync(CancellationToken cancellationToken = default)
    {
        _dnsSinkhole.ClearSessionDomains();
        _firewallAndDoh.ClearSessionUrlBlocklist();
        await _hostsManager.ClearSessionSectionAsync(cancellationToken).ConfigureAwait(false);
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> VerifyAndRestoreIntegrityAsync(CancellationToken cancellationToken = default) =>
        VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive: true, cancellationToken);

    public async Task<bool> VerifyAndRestoreIntegrityAsync(
        bool sessionBlocksShouldBeActive,
        CancellationToken cancellationToken = default)
    {
        if (!sessionBlocksShouldBeActive)
        {
            if (_dnsSinkhole.SessionDomainCount > 0)
            {
                _dnsSinkhole.ClearSessionDomains();
            }
            _firewallAndDoh.ClearSessionUrlBlocklist();
        }

        bool intact = await _hostsManager
            .VerifyAndRestoreIntegrityAsync(allowSessionSection: sessionBlocksShouldBeActive, cancellationToken)
            .ConfigureAwait(false);

        if (!intact)
        {
            await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);
        }
        return intact;
    }

    public Task SetSessionNetworkHardeningAsync(
        bool enabled,
        IReadOnlyCollection<string> blockedExecutablePaths,
        CancellationToken cancellationToken = default)
    {
        return enabled
            ? _firewallAndDoh.ApplySessionHardeningAsync(blockedExecutablePaths, cancellationToken)
            : _firewallAndDoh.ClearSessionHardeningAsync(cancellationToken);
    }

    public Task FlushDnsCacheAsync(CancellationToken cancellationToken = default) =>
        HostsFileManager.FlushWindowsDnsCacheAsync();

    public int EvictExpiredDnsCacheEntries() =>
        _dnsSinkhole.EvictExpiredCacheEntries();

    public async Task<(bool SinkholeHealthy, string UpstreamProbeSummary, int RepairedAdapters)> RunNetworkSelfHealAsync(
        CancellationToken cancellationToken = default)
    {
        // 1. Restart or start LocalDnsSinkholeServer if stalled, and clear any poisoned cache
        bool healthy;
        if (!_dnsSinkhole.IsRunning)
        {
            healthy = await _dnsSinkhole.TryStartAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _dnsSinkhole.ClearResponseCache();
            healthy = true;
        }

        // 2. Probe upstream DNS resolvers (1.1.1.1, 8.8.8.8, saved ISP DNS)
        (bool upstreamOk, string probeSummary) = await _dnsSinkhole
            .ProbeUpstreamResolversAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!upstreamOk && healthy)
        {
            // Attempt full sinkhole listener restart if upstream probe failed
            healthy = await _dnsSinkhole.RestartAsync(cancellationToken).ConfigureAwait(false);
            (upstreamOk, probeSummary) = await _dnsSinkhole
                .ProbeUpstreamResolversAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // 3. Re-check & repair IPv4/IPv6 adapter DNS bindings cleanly (never overwrites original-dns-backup.json)
        int repairedAdapters = 0;
        if (healthy && _manageSystemAdapterDns)
        {
            (bool anyBound, int reboundCount) = await _dnsAdapterManager
                .EnsureActiveAdaptersBoundToLocalSinkholeAsync(cancellationToken)
                .ConfigureAwait(false);
            _sinkholeBoundToAdapters = anyBound;
            repairedAdapters = reboundCount;
        }

        _firewallAndDoh.ApplyPermanentDohPolicy();
        await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);

        return (healthy && upstreamOk, probeSummary, repairedAdapters);
    }

    private void StartAdapterRebindWatchersIfNeeded()
    {
        if (_networkWatchersStarted)
        {
            return;
        }

        _networkWatchersStarted = true;
        _rebindLoopCts = new CancellationTokenSource();
        CancellationToken token = _rebindLoopCts.Token;

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        // Re-check active IPEnabled adapters every 30 seconds (catches late Wi-Fi boot, Sleep/Wake, or DHCP renewals)
        _rebindLoopTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    await RebindAdaptersSafeAsync("periodic 30s check", token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void OnNetworkChanged(object? sender, EventArgs e) =>
        ScheduleDebouncedNetworkRebind("NetworkAddressChanged");

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            ScheduleDebouncedNetworkRebind("NetworkAvailabilityChanged");
        }
    }

    private void ScheduleDebouncedNetworkRebind(string reason)
    {
        CancellationTokenSource? cts = _rebindLoopCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _networkChangeRebindQueued, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Brief 1.5s debounce so Wi-Fi/DHCP settles before binding adapter DNS to 127.0.0.1
                await Task.Delay(TimeSpan.FromMilliseconds(1500), cts.Token).ConfigureAwait(false);
                await RebindAdaptersSafeAsync(reason, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _networkChangeRebindQueued, 0);
            }
        }, CancellationToken.None);
    }

    private async Task RebindAdaptersSafeAsync(string trigger, CancellationToken token)
    {
        if (!_dnsSinkhole.IsRunning || !_manageSystemAdapterDns || token.IsCancellationRequested)
        {
            return;
        }

        (bool anyBound, int reboundCount) = await _dnsAdapterManager
            .EnsureActiveAdaptersBoundToLocalSinkholeAsync(token)
            .ConfigureAwait(false);

        if (anyBound)
        {
            _sinkholeBoundToAdapters = true;
        }

        if (reboundCount > 0)
        {
            _logger?.LogInformation(
                "Re-bound {Count} adapter(s) to 127.0.0.1 following {Trigger}; flushing DNS cache.",
                reboundCount,
                trigger);
            await FlushDnsCacheAsync(token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Stop NetworkChange watchers and 30s timer BEFORE restoring original DNS so no re-bind races shutdown!
        if (_networkWatchersStarted)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _networkWatchersStarted = false;
        }

        if (_rebindLoopCts is not null)
        {
            await _rebindLoopCts.CancelAsync().ConfigureAwait(false);
            if (_rebindLoopTask is not null)
            {
                try { await _rebindLoopTask.ConfigureAwait(false); } catch { }
            }
            _rebindLoopCts.Dispose();
            _rebindLoopCts = null;
            _rebindLoopTask = null;
        }

        // Always restore original Windows adapter DNS settings BEFORE stopping the local DNS sinkhole
        // so the PC is never left pointing to 127.0.0.1 without an active listener!
        if (_sinkholeBoundToAdapters)
        {
            await _dnsAdapterManager.RestoreOriginalAdapterDnsAsync().ConfigureAwait(false);
            _sinkholeBoundToAdapters = false;
        }

        await _dnsSinkhole.DisposeAsync().ConfigureAwait(false);
        _logger?.LogInformation("WindowsCompositeNetworkBlocker shut down cleanly.");
    }
}
