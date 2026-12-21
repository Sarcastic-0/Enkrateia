using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// Manages session-scoped browser &amp; firewall hardening WITHOUT blocking VPNs, proxies, Tor, or VPN extensions:
/// 1. Optional Chromium DnsOverHttpsMode = "off" policy (Chrome/Edge/Brave) for Layer 1 Local DNS Sinkhole reliability.
/// 2. Small capped Chromium URLBlocklist pre-filter (max 250 session social-media domains during STUDY_LOCKED)
///    which evaluates BEFORE browser VPN/proxy tunnels without ever dumping 195k+ permanent domains into the Registry.
/// 3. Windows Firewall outbound block rules for blocked game executables during STUDY_LOCKED.
/// </summary>
public sealed class FirewallAndDohManager
{
    public const string FirewallRulePrefix = "Enkrateia_Block_";
    public const int MaxRegistryUrlBlocklistEntries = 250;

    private const string ManagedDohMarkerValueName = "EnkrateiaManagedDoh";
    private const string PriorDohValueBackupName = "EnkrateiaPriorDohMode";
    private const string ManagedUrlBlocklistMarkerValueName = "EnkrateiaManagedUrlBlocklist";

    private static readonly string[] DefaultChromiumPolicySubKeys =
    [
        @"SOFTWARE\Policies\Google\Chrome",
        @"SOFTWARE\Policies\Microsoft\Edge",
        @"SOFTWARE\Policies\BraveSoftware\Brave"
    ];

    private readonly RegistryKey _rootHive;
    private readonly string[] _chromiumPolicySubKeys;
    private readonly ILogger? _logger;
    private readonly HashSet<string> _activeFirewallRuleNames = new(StringComparer.OrdinalIgnoreCase);

    public FirewallAndDohManager(
        ILogger? logger = null,
        RegistryKey? rootHive = null,
        string[]? chromiumPolicySubKeys = null)
    {
        _logger = logger;
        _rootHive = rootHive ?? Registry.LocalMachine;
        _chromiumPolicySubKeys = chromiumPolicySubKeys is { Length: > 0 }
            ? chromiumPolicySubKeys
            : DefaultChromiumPolicySubKeys;
    }

    /// <summary>
    /// Enforces Chromium DnsOverHttpsMode = "off" 24/7 (without touching VPNs, proxies, Tor, or extensions)
    /// so Chrome, Edge, and Brave always resolve through the 127.0.0.1 / [::1] Local DNS Sinkhole even in IDLE.
    /// </summary>
    public void ApplyPermanentDohPolicy() =>
        SetChromiumDohDisablePolicies(enableLockdown: true);

    public async Task ApplySessionHardeningAsync(
        IReadOnlyCollection<string> blockedExecutablePaths,
        CancellationToken cancellationToken = default)
    {
        SetChromiumDohDisablePolicies(enableLockdown: true);
        await SyncOutboundFirewallBlocksAsync(blockedExecutablePaths, cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearSessionHardeningAsync(CancellationToken cancellationToken = default)
    {
        // Keep DnsOverHttpsMode = "off" active 24/7 for permanent sinkhole protection (cleaned up on uninstall-cleanup.ps1);
        // clear ONLY session-scoped URLBlocklist and outbound game Firewall rules!
        ClearSessionUrlBlocklist();
        await RemoveAllManagedFirewallRulesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a small capped list (max 250) of active session social-media domains to Chromium URLBlocklist
    /// (Chrome, Edge, Brave). Evaluates prior to browser proxy/VPN tunnels without blocking VPNs themselves.
    /// </summary>
    public void ApplySessionUrlBlocklist(IReadOnlyCollection<string> sessionDomains)
    {
        ArgumentNullException.ThrowIfNull(sessionDomains);

        // Deduplicate apex forms (e.g. 'youtube.com' already matches 'www.youtube.com' in Chromium URLBlocklist)
        string[] cappedEntries = sessionDomains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().ToLowerInvariant())
            .Select(d => d.StartsWith("www.", StringComparison.Ordinal) ? d[4..] : d)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal)
            .Take(MaxRegistryUrlBlocklistEntries)
            .ToArray();

        if (cappedEntries.Length == 0)
        {
            ClearSessionUrlBlocklist();
            return;
        }

        foreach (string subKeyPath in _chromiumPolicySubKeys)
        {
            try
            {
                using RegistryKey policyKey = _rootHive.CreateSubKey(subKeyPath, writable: true);
                policyKey.SetValue(ManagedUrlBlocklistMarkerValueName, 1, RegistryValueKind.DWord);

                policyKey.DeleteSubKeyTree("URLBlocklist", throwOnMissingSubKey: false);
                using RegistryKey urlListKey = policyKey.CreateSubKey("URLBlocklist", writable: true);
                for (int i = 0; i < cappedEntries.Length; i++)
                {
                    urlListKey.SetValue((i + 1).ToString(), cappedEntries[i], RegistryValueKind.String);
                }
            }
            catch (UnauthorizedAccessException)
            {
                _logger?.LogDebug("Skipping Chromium URLBlocklist policy at {Key} (not running elevated).", subKeyPath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error applying Chromium URLBlocklist policy at {Key}.", subKeyPath);
            }
        }
    }

    public void ClearSessionUrlBlocklist()
    {
        foreach (string subKeyPath in _chromiumPolicySubKeys)
        {
            try
            {
                using RegistryKey? policyKey = _rootHive.OpenSubKey(subKeyPath, writable: true);
                if (policyKey is null)
                {
                    continue;
                }

                if (policyKey.GetValue(ManagedUrlBlocklistMarkerValueName) is int managed && managed == 1)
                {
                    policyKey.DeleteSubKeyTree("URLBlocklist", throwOnMissingSubKey: false);
                    policyKey.DeleteValue(ManagedUrlBlocklistMarkerValueName, throwOnMissingValue: false);
                }
            }
            catch (UnauthorizedAccessException)
            {
                _logger?.LogDebug("Skipping Chromium URLBlocklist cleanup at {Key} (not running elevated).", subKeyPath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error clearing Chromium URLBlocklist policy at {Key}.", subKeyPath);
            }
        }
    }

    private void SetChromiumDohDisablePolicies(bool enableLockdown)
    {
        foreach (string subKeyPath in _chromiumPolicySubKeys)
        {
            try
            {
                if (enableLockdown)
                {
                    using RegistryKey key = _rootHive.CreateSubKey(subKeyPath, writable: true);
                    object? marker = key.GetValue(ManagedDohMarkerValueName);
                    if (marker is null)
                    {
                        if (key.GetValue("DnsOverHttpsMode") is string existingMode)
                        {
                            key.SetValue(PriorDohValueBackupName, existingMode, RegistryValueKind.String);
                        }
                        key.SetValue(ManagedDohMarkerValueName, 1, RegistryValueKind.DWord);
                    }
                    key.SetValue("DnsOverHttpsMode", "off", RegistryValueKind.String);
                }
                else
                {
                    using RegistryKey? key = _rootHive.OpenSubKey(subKeyPath, writable: true);
                    if (key is null)
                    {
                        continue;
                    }

                    if (key.GetValue(ManagedDohMarkerValueName) is int managed && managed == 1)
                    {
                        if (key.GetValue(PriorDohValueBackupName) is string prior)
                        {
                            key.SetValue("DnsOverHttpsMode", prior, RegistryValueKind.String);
                            key.DeleteValue(PriorDohValueBackupName, throwOnMissingValue: false);
                        }
                        else
                        {
                            key.DeleteValue("DnsOverHttpsMode", throwOnMissingValue: false);
                        }
                        key.DeleteValue(ManagedDohMarkerValueName, throwOnMissingValue: false);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                _logger?.LogDebug("Skipping DoH registry policy at {Key} (not running elevated).", subKeyPath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error updating DoH policy at {Key}.", subKeyPath);
            }
        }
    }

    private async Task SyncOutboundFirewallBlocksAsync(
        IReadOnlyCollection<string> blockedExecutablePaths,
        CancellationToken cancellationToken)
    {
        await RemoveAllManagedFirewallRulesAsync(cancellationToken).ConfigureAwait(false);

        foreach (string rawPath in blockedExecutablePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(rawPath);
            string safeRuleName = $"{FirewallRulePrefix}{Path.GetFileNameWithoutExtension(fullPath)}_{Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath)):X8}";

            string args = $"advfirewall firewall add rule name=\"{safeRuleName}\" dir=out action=block program=\"{fullPath}\" enable=yes profile=any";
            if (await RunNetshAsync(args, cancellationToken).ConfigureAwait(false))
            {
                _activeFirewallRuleNames.Add(safeRuleName);
            }
        }
    }

    private async Task RemoveAllManagedFirewallRulesAsync(CancellationToken cancellationToken)
    {
        foreach (string ruleName in _activeFirewallRuleNames.ToArray())
        {
            await RunNetshAsync($"advfirewall firewall delete rule name=\"{ruleName}\"", cancellationToken).ConfigureAwait(false);
        }
        _activeFirewallRuleNames.Clear();
    }

    private static async Task<bool> RunNetshAsync(string arguments, CancellationToken token)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (proc is null)
            {
                return false;
            }

            await proc.WaitForExitAsync(token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
