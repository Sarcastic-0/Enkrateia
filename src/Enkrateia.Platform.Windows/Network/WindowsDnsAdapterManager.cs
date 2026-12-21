using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// Persisted snapshot of an adapter's original DNS configuration prior to Enkrateia binding 127.0.0.1.
/// Used by both graceful service shutdown and scripts\uninstall-cleanup.ps1 so internet access is never left broken.
/// </summary>
public sealed record AdapterDnsBackupEntry(
    string SettingId,
    string Description,
    string InterfaceAlias,
    bool WasDhcpDns,
    IReadOnlyList<string> StaticIpv4DnsServers,
    IReadOnlyList<string>? ObservedOriginalIpv4DnsServers = null);

public sealed record DnsAdapterBackupDocument(
    DateTimeOffset CapturedUtc,
    IReadOnlyList<AdapterDnsBackupEntry> Adapters);

/// <summary>
/// Safely points active physical/connected Windows network adapters to 127.0.0.1 while LocalDnsSinkholeServer
/// is verified healthy, and guarantees atomic restoration back to original Static DNS or DHCP.
/// </summary>
public sealed class WindowsDnsAdapterManager
{
    private readonly string _backupJsonPath;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private bool _boundInCurrentProcess;

    public WindowsDnsAdapterManager(string backupJsonPath, ILogger? logger = null)
    {
        _backupJsonPath = Path.GetFullPath(backupJsonPath);
        _logger = logger;
    }

    public string BackupFilePath => _backupJsonPath;

    /// <summary>
    /// Captures original DNS servers for any newly discovered adapters (never overwriting an existing backup
    /// or recording 127.0.0.1 as original) and ensures every active IP-enabled adapter is bound to 127.0.0.1.
    /// Idempotent: skips adapters already pointing strictly to 127.0.0.1 so periodic 30s checks are near-zero cost.
    /// Returns true if at least one active adapter is bound to 127.0.0.1.
    /// </summary>
    public Task<bool> BindActiveAdaptersToLocalSinkholeAsync(CancellationToken cancellationToken = default) =>
        EnsureActiveAdaptersBoundToLocalSinkholeAsync(cancellationToken).ContinueWith(t => t.Result.AnyAdapterBound, cancellationToken);

    public async Task<(bool AnyAdapterBound, int ReboundCount)> EnsureActiveAdaptersBoundToLocalSinkholeAsync(
        CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureOriginalDnsBackupCapturedAsync(cancellationToken).ConfigureAwait(false);

            // SELECT * is required by WMI InvokeMethod so key property 'Index' is populated on every ManagementObject.
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");
            using ManagementObjectCollection configs = searcher.Get();

            int alreadyBound = 0;
            int rebound = 0;
            foreach (ManagementObject config in configs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (config)
                {
                    string[] currentDns = (config["DNSServerSearchOrder"] as string[]) ?? Array.Empty<string>();
                    if (currentDns.Length == 1 && string.Equals(currentDns[0], "127.0.0.1", StringComparison.Ordinal))
                    {
                        alreadyBound++;
                        continue;
                    }

                    using ManagementBaseObject inParams = config.GetMethodParameters("SetDNSServerSearchOrder");
                    inParams["DNSServerSearchOrder"] = new[] { "127.0.0.1" };
                    using ManagementBaseObject? outParams = config.InvokeMethod("SetDNSServerSearchOrder", inParams, null);
                    uint returnCode = outParams?["ReturnValue"] is uint code ? code : 999u;
                    if (returnCode is 0 or 1)
                    {
                        rebound++;
                    }
                }
            }

            bool anyBound = (alreadyBound + rebound) > 0;
            _boundInCurrentProcess = anyBound;

            // Also bind active connected IPv6 adapters to ::1 when not already bound (closes IPv6 DNS leaks!)
            int ipv6Rebound = await EnsureActiveIpv6AdaptersBoundAsync(cancellationToken).ConfigureAwait(false);
            rebound += ipv6Rebound;

            if (rebound > 0)
            {
                _logger?.LogInformation(
                    "Bound/re-bound {ReboundCount} Windows network adapter DNS binding(s) to 127.0.0.1 / ::1 ({AlreadyBound} IPv4 already bound).",
                    rebound,
                    alreadyBound);
            }

            return (anyBound, rebound);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not bind Windows network adapter DNS to 127.0.0.1 (requires elevation).");
            return (false, 0);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Restores all backed-up Windows network adapters back to their original Static DNS servers or automatic DHCP.
    /// Also clears any orphaned 127.0.0.1 DNS entries back to DHCP even if the backup file was deleted.
    /// </summary>
    public async Task RestoreOriginalAdapterDnsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            DnsAdapterBackupDocument? backup = null;
            if (File.Exists(_backupJsonPath))
            {
                string json = await File.ReadAllTextAsync(_backupJsonPath, cancellationToken).ConfigureAwait(false);
                backup = JsonSerializer.Deserialize<DnsAdapterBackupDocument>(json);
            }

            Dictionary<string, AdapterDnsBackupEntry> bySettingId = backup?.Adapters
                .ToDictionary(a => a.SettingId, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, AdapterDnsBackupEntry>(StringComparer.OrdinalIgnoreCase);

            // SELECT * is required by WMI InvokeMethod so key property 'Index' is populated on every ManagementObject.
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");
            using ManagementObjectCollection configs = searcher.Get();

            foreach (ManagementObject config in configs)
            {
                using (config)
                {
                    string settingId = (config["SettingID"] as string) ?? string.Empty;
                    string[] currentDns = (config["DNSServerSearchOrder"] as string[]) ?? Array.Empty<string>();

                    if (bySettingId.TryGetValue(settingId, out AdapterDnsBackupEntry? entry))
                    {
                        using ManagementBaseObject inParams = config.GetMethodParameters("SetDNSServerSearchOrder");
                        inParams["DNSServerSearchOrder"] = entry.WasDhcpDns || entry.StaticIpv4DnsServers.Count == 0
                            ? null // null resets Win32_NetworkAdapterConfiguration back to automatic DHCP DNS!
                            : entry.StaticIpv4DnsServers.ToArray();
                        config.InvokeMethod("SetDNSServerSearchOrder", inParams, null);
                    }
                    else if (currentDns.Length == 1 && currentDns[0] == "127.0.0.1")
                    {
                        // Fail-safe: never leave an adapter stranded on 127.0.0.1 without a running sinkhole
                        using ManagementBaseObject inParams = config.GetMethodParameters("SetDNSServerSearchOrder");
                        inParams["DNSServerSearchOrder"] = null;
                        config.InvokeMethod("SetDNSServerSearchOrder", inParams, null);
                    }
                }
            }

            if (File.Exists(_backupJsonPath))
            {
                File.Delete(_backupJsonPath);
            }

            // Also restore any IPv6 adapters pointing to ::1 back to automatic DHCPv6/RA
            await RestoreIpv6LoopbackAdaptersAsync(cancellationToken).ConfigureAwait(false);

            _boundInCurrentProcess = false;
            _logger?.LogInformation("Restored Windows network adapter DNS settings cleanly (IPv4 & IPv6).");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error while restoring Windows network adapter DNS settings.");
        }
    }

    private static async Task<int> EnsureActiveIpv6AdaptersBoundAsync(CancellationToken token)
    {
        int rebound = 0;
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            token.ThrowIfCancellationRequested();
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties props = nic.GetIPProperties();
            IPAddress[] v6Dns = props.DnsAddresses
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6)
                .ToArray();

            if (v6Dns.Length == 0)
            {
                // Adapter has no IPv6 DNS servers configured -> nothing to leak
                continue;
            }

            if (v6Dns.Length == 1 && v6Dns[0].Equals(IPAddress.IPv6Loopback))
            {
                // Already bound strictly to ::1 -> zero flapping!
                continue;
            }

            if (await RunNetshQuietAsync($"interface ipv6 set dnsservers name=\"{nic.Name}\" source=static address=::1 validate=no", token).ConfigureAwait(false))
            {
                rebound++;
            }
        }
        return rebound;
    }

    private static async Task RestoreIpv6LoopbackAdaptersAsync(CancellationToken token)
    {
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                IPInterfaceProperties props = nic.GetIPProperties();
                bool hasLoopbackV6 = props.DnsAddresses.Any(ip => ip.Equals(IPAddress.IPv6Loopback));
                if (hasLoopbackV6)
                {
                    await RunNetshQuietAsync($"interface ipv6 set dnsservers name=\"{nic.Name}\" source=dhcp", token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<bool> RunNetshQuietAsync(string arguments, CancellationToken token)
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
            if (proc is null) return false;
            await proc.WaitForExitAsync(token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task EnsureOriginalDnsBackupCapturedAsync(CancellationToken cancellationToken)
    {
        var existingById = new Dictionary<string, AdapterDnsBackupEntry>(StringComparer.OrdinalIgnoreCase);
        bool hadExistingFile = File.Exists(_backupJsonPath);

        if (hadExistingFile)
        {
            try
            {
                string existingJson = await File.ReadAllTextAsync(_backupJsonPath, cancellationToken).ConfigureAwait(false);
                DnsAdapterBackupDocument? existingDoc = JsonSerializer.Deserialize<DnsAdapterBackupDocument>(existingJson);
                if (existingDoc?.Adapters is not null)
                {
                    foreach (AdapterDnsBackupEntry entry in existingDoc.Adapters)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.SettingId))
                        {
                            existingById[entry.SettingId] = entry;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        Dictionary<string, (string Alias, bool IsDhcpDns)> netInfoByGuid = CaptureAdapterDhcpDnsFlags();
        bool addedNewAdapter = false;

        using var searcher = new ManagementObjectSearcher(
            "SELECT * FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");
        using ManagementObjectCollection configs = searcher.Get();

        foreach (ManagementObject config in configs)
        {
            using (config)
            {
                string settingId = (config["SettingID"] as string) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(settingId) || existingById.ContainsKey(settingId))
                {
                    // Existing adapter already has pre-sinkhole DNS saved; never overwrite it with 127.0.0.1!
                    continue;
                }

                string description = (config["Description"] as string) ?? string.Empty;
                string[] currentServers = ((config["DNSServerSearchOrder"] as string[]) ?? Array.Empty<string>())
                    .Where(ip => !string.Equals(ip, "127.0.0.1", StringComparison.Ordinal) &&
                                 !string.Equals(ip, "::1", StringComparison.Ordinal))
                    .ToArray();

                bool wasDhcp = true;
                string alias = description;
                if (netInfoByGuid.TryGetValue(settingId, out var info))
                {
                    alias = info.Alias;
                    wasDhcp = info.IsDhcpDns;
                }
                else if (currentServers.Length > 0)
                {
                    wasDhcp = false;
                }

                existingById[settingId] = new AdapterDnsBackupEntry(
                    SettingId: settingId,
                    Description: description,
                    InterfaceAlias: alias,
                    WasDhcpDns: wasDhcp || currentServers.Length == 0,
                    StaticIpv4DnsServers: wasDhcp ? Array.Empty<string>() : currentServers,
                    ObservedOriginalIpv4DnsServers: currentServers);
                addedNewAdapter = true;
            }
        }

        if (hadExistingFile && !addedNewAdapter)
        {
            return;
        }

        string? dir = Path.GetDirectoryName(_backupJsonPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var doc = new DnsAdapterBackupDocument(DateTimeOffset.UtcNow, existingById.Values.ToArray());
        string json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_backupJsonPath, json, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads non-loopback IPv4 DNS servers saved in original-dns-backup.json so LocalDnsSinkholeServer can use
    /// the user's original ISP/router DNS as a fast failover upstream after 1.1.1.1 and 8.8.8.8.
    /// </summary>
    public async Task<IReadOnlyList<IPAddress>> GetSavedOriginalIpv4DnsServersAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<IPAddress>();
        if (!File.Exists(_backupJsonPath))
        {
            return results;
        }

        try
        {
            string json = await File.ReadAllTextAsync(_backupJsonPath, cancellationToken).ConfigureAwait(false);
            DnsAdapterBackupDocument? doc = JsonSerializer.Deserialize<DnsAdapterBackupDocument>(json);
            if (doc?.Adapters is null)
            {
                return results;
            }

            var seen = new HashSet<IPAddress>();
            foreach (AdapterDnsBackupEntry entry in doc.Adapters)
            {
                IEnumerable<string> candidates = (entry.StaticIpv4DnsServers ?? Array.Empty<string>())
                    .Concat(entry.ObservedOriginalIpv4DnsServers ?? Array.Empty<string>());

                foreach (string rawIp in candidates)
                {
                    if (IPAddress.TryParse(rawIp, out IPAddress? parsed) &&
                        parsed.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(parsed) &&
                        !parsed.Equals(IPAddress.Any) &&
                        seen.Add(parsed))
                    {
                        results.Add(parsed);
                    }
                }
            }
        }
        catch
        {
        }

        return results;
    }

    private static Dictionary<string, (string Alias, bool IsDhcpDns)> CaptureAdapterDhcpDnsFlags()
    {
        var map = new Dictionary<string, (string Alias, bool IsDhcpDns)>(StringComparer.OrdinalIgnoreCase);

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Check registry NameServer value under Tcpip\Parameters\Interfaces\<GUID>:
            // Empty NameServer string means DNS is obtained automatically via DHCP!
            string guid = nic.Id;
            bool isDhcpDns = true;
            try
            {
                using Microsoft.Win32.RegistryKey? regKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid}");
                string? staticNameServer = regKey?.GetValue("NameServer") as string;
                isDhcpDns = string.IsNullOrWhiteSpace(staticNameServer);
            }
            catch
            {
                // Default safely to DHCP if unreadable
            }

            map[guid] = (nic.Name, isDhcpDns);
        }

        return map;
    }
}
