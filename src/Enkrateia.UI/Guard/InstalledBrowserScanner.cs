using System.Collections.Frozen;
using System.IO;
using Microsoft.Win32;

namespace Enkrateia.UI.Guard;

public sealed record BrowserDiscoveryResult(
    FrozenSet<string> AllMonitoredProcessNames,
    IReadOnlyList<string> DynamicallyDiscoveredBrowsers);

/// <summary>
/// Dynamically discovers all web browsers registered on Windows by scanning:
/// 1. HKLM &amp; HKCU SOFTWARE\Clients\StartMenuInternet\*\shell\open\command
/// 2. HKLM &amp; HKCU SOFTWARE\RegisteredApplications -> Capabilities\URLAssociations (http/https) -> ProgID\shell\open\command
/// Merges discovered executables with a comprehensive built-in Chromium, Gecko, and niche browser list.
/// </summary>
public sealed class InstalledBrowserScanner
{
    public static readonly string[] BuiltInBrowserProcessNames =
    [
        "chrome",
        "msedge",
        "brave",
        "opera",
        "opera_gx",
        "firefox",
        "vivaldi",
        "arc",
        "zen",
        "librewolf",
        "waterfox",
        "floorp",
        "thorium",
        "yandex",
        "browser", // Yandex Browser executable name (browser.exe)
        "chromium",
        "comet",
        "dia",
        "tor",
        "palemoon",
        "pale moon",
        "maxthon",
        "duckduckgo",
        "iron",
        "supermium",
        "midori",
        "slimjet",
        "whale",
        "mullvadbrowser"
    ];

    private static readonly HashSet<string> ExcludedNonBrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "rundll32",
        "cmd",
        "powershell",
        "pwsh",
        "msiexec",
        "conhost",
        "svchost",
        "enkrateia.ui",
        "enkrateia.service",
        "enkrateia.blockedstub"
    };

    private readonly RegistryKey _hklmRoot;
    private readonly RegistryKey _hkcuRoot;
    private readonly RegistryKey _classesRoot;
    private readonly string _startMenuInternetSubKey;
    private readonly string _registeredAppsSubKey;

    public InstalledBrowserScanner(
        RegistryKey? hklmRoot = null,
        RegistryKey? hkcuRoot = null,
        RegistryKey? classesRoot = null,
        string startMenuInternetSubKey = @"SOFTWARE\Clients\StartMenuInternet",
        string registeredAppsSubKey = @"SOFTWARE\RegisteredApplications")
    {
        _hklmRoot = hklmRoot ?? Registry.LocalMachine;
        _hkcuRoot = hkcuRoot ?? Registry.CurrentUser;
        _classesRoot = classesRoot ?? Registry.ClassesRoot;
        _startMenuInternetSubKey = startMenuInternetSubKey;
        _registeredAppsSubKey = registeredAppsSubKey;
    }

    public BrowserDiscoveryResult Discover()
    {
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan HKLM & HKCU StartMenuInternet
        ScanStartMenuInternet(_hklmRoot, discovered);
        ScanStartMenuInternet(_hkcuRoot, discovered);

        // 2. Scan HKLM & HKCU RegisteredApplications -> URLAssociations (http / https)
        ScanRegisteredApplications(_hklmRoot, discovered);
        ScanRegisteredApplications(_hkcuRoot, discovered);

        // 3. Merge built-in comprehensive list + dynamically discovered browsers
        var all = new HashSet<string>(BuiltInBrowserProcessNames, StringComparer.OrdinalIgnoreCase);
        foreach (string procName in discovered)
        {
            all.Add(procName);
        }

        string[] sortedDiscovered = discovered.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        return new BrowserDiscoveryResult(
            AllMonitoredProcessNames: all.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            DynamicallyDiscoveredBrowsers: sortedDiscovered);
    }

    private void ScanStartMenuInternet(RegistryKey rootHive, HashSet<string> discovered)
    {
        try
        {
            using RegistryKey? clientsKey = rootHive.OpenSubKey(_startMenuInternetSubKey);
            if (clientsKey is null)
            {
                return;
            }

            foreach (string browserKeyName in clientsKey.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? cmdKey = clientsKey.OpenSubKey($@"{browserKeyName}\shell\open\command");
                    string? command = cmdKey?.GetValue(null) as string;
                    if (TryExtractProcessNameFromCommand(command, out string procName))
                    {
                        discovered.Add(procName);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private void ScanRegisteredApplications(RegistryKey rootHive, HashSet<string> discovered)
    {
        try
        {
            using RegistryKey? regAppsKey = rootHive.OpenSubKey(_registeredAppsSubKey);
            if (regAppsKey is null)
            {
                return;
            }

            foreach (string appName in regAppsKey.GetValueNames())
            {
                try
                {
                    string? capabilitiesPath = regAppsKey.GetValue(appName) as string;
                    if (string.IsNullOrWhiteSpace(capabilitiesPath))
                    {
                        continue;
                    }

                    using RegistryKey? urlAssocKey = rootHive.OpenSubKey($@"{capabilitiesPath}\URLAssociations");
                    if (urlAssocKey is null)
                    {
                        continue;
                    }

                    string? httpProgId = urlAssocKey.GetValue("http") as string;
                    string? httpsProgId = urlAssocKey.GetValue("https") as string;

                    TryResolveProgIdCommand(httpProgId, discovered);
                    TryResolveProgIdCommand(httpsProgId, discovered);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private void TryResolveProgIdCommand(string? progId, HashSet<string> discovered)
    {
        if (string.IsNullOrWhiteSpace(progId))
        {
            return;
        }

        string commandPath = $@"{progId}\shell\open\command";
        string? command = null;

        try
        {
            using RegistryKey? hkcrCmd = _classesRoot.OpenSubKey(commandPath);
            command = hkcrCmd?.GetValue(null) as string;
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            try
            {
                using RegistryKey? hklmCmd = _hklmRoot.OpenSubKey($@"SOFTWARE\Classes\{commandPath}");
                command = hklmCmd?.GetValue(null) as string;
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            try
            {
                using RegistryKey? hkcuCmd = _hkcuRoot.OpenSubKey($@"SOFTWARE\Classes\{commandPath}");
                command = hkcuCmd?.GetValue(null) as string;
            }
            catch
            {
            }
        }

        if (TryExtractProcessNameFromCommand(command, out string procName))
        {
            discovered.Add(procName);
        }
    }

    /// <summary>
    /// Extracts the normalized process name (without .exe) from a Windows shell\open\command string
    /// such as '"C:\Program Files\Arc\Arc.exe" -- "%1"' or 'C:\Browsers\Floorp\floorp.exe %1'.
    /// </summary>
    public static bool TryExtractProcessNameFromCommand(string? commandLine, out string processName)
    {
        processName = string.Empty;
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string trimmed = commandLine.Trim();
        string exePath;

        if (trimmed[0] == '"')
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote <= 1)
            {
                return false;
            }
            exePath = trimmed[1..closingQuote];
        }
        else
        {
            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                exePath = trimmed[..(exeIdx + 4)];
            }
            else
            {
                int firstSpace = trimmed.IndexOf(' ');
                exePath = firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
            }
        }

        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string fileName = Path.GetFileNameWithoutExtension(exePath).Trim();
        if (string.IsNullOrWhiteSpace(fileName) || ExcludedNonBrowserProcesses.Contains(fileName))
        {
            return false;
        }

        processName = fileName.ToLowerInvariant();
        return true;
    }
}
