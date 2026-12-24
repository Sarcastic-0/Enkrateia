namespace Enkrateia.Core.Blocking;

/// <summary>
/// 24/7 OS-agnostic detector for Tor Browser &amp; Tor pluggable-transport processes across Windows and Linux.
/// Strictly targets Tor Browser while NEVER blocking normal Mozilla Firefox or any VPN client/service
/// (WireGuard, OpenVPN, ProtonVPN, Mullvad, Cloudflare WARP, Tailscale, NordVPN, etc.).
/// </summary>
public static class TorBrowserDetector
{
    private static readonly HashSet<string> AlwaysBlockedTorStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "tor",
        "obfs4proxy",
        "snowflake-client",
        "meek-client",
        "conjure-client",
        "lyrebird",
        "torbrowser",
        "tor-browser",
        "start-tor-browser"
    };

    private static readonly HashSet<string> FirefoxFamilyStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "firefox",
        "firefox.real",
        "firefox-bin",
        "firefox-esr"
    };

    private static readonly string[] TorPathMarkers =
    [
        "/tor browser/",
        "/tor-browser/",
        "/torbrowser/",
        "/torbrowser_en-us/",
        "/browser/torbrowser/",
        "/tor-browser-linux",
        "/torbrowser-launcher/"
    ];

    /// <summary>
    /// Returns true if the process is a Tor daemon/transport or a Firefox binary launched from a Tor Browser directory.
    /// Returns false for normal Mozilla Firefox and all VPN clients/services.
    /// </summary>
    public static bool IsTorBrowserProcess(
        string? processName,
        string? executablePath = null,
        string? commandLine = null)
    {
        string stem = NormalizeStem(processName);
        if (string.IsNullOrEmpty(stem))
        {
            return false;
        }

        if (AlwaysBlockedTorStems.Contains(stem))
        {
            return true;
        }

        // For Firefox-family executables, ONLY block if the executable path or command line clearly belongs to Tor Browser.
        if (FirefoxFamilyStems.Contains(stem))
        {
            return ContainsTorDirectoryMarker(executablePath) || ContainsTorDirectoryMarker(commandLine);
        }

        // Also catch renamed/wrapper binaries sitting directly inside a Tor Browser directory.
        if (!string.IsNullOrWhiteSpace(executablePath) && ContainsTorDirectoryMarker(executablePath))
        {
            return true;
        }

        return false;
    }

    public static bool RequiresPathInspection(string? processName)
    {
        string stem = NormalizeStem(processName);
        return FirefoxFamilyStems.Contains(stem);
    }

    public static bool ContainsTorDirectoryMarker(string? rawPathOrCmdLine)
    {
        if (string.IsNullOrWhiteSpace(rawPathOrCmdLine))
        {
            return false;
        }

        string normalized = rawPathOrCmdLine.Replace('\\', '/');
        foreach (string marker in TorPathMarkers)
        {
            if (normalized.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeStem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string name = Path.GetFileName(raw.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name;
    }
}
