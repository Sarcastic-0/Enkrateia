using System.Text;
using System.Text.RegularExpressions;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;
using Enkrateia.Platform.Windows.Blocking;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Enkrateia.Platform.Windows.Games;

public sealed record InstalledAppScannerOptions(
    IReadOnlyList<string>? StartMenuDirectoriesOverride = null,
    bool ScanWindowsUninstallRegistry = true);

/// <summary>
/// Scans installed Windows desktop applications from:
/// - HKLM / HKLM(WOW6432Node) / HKCU Uninstall registry keys
/// - Start Menu .lnk shortcuts (via lightweight zero-COM Shell Link path extraction)
/// Filters out system components, redistributables, uninstallers, updaters, and Enkrateia binaries.
/// </summary>
public sealed class WindowsInstalledAppScanner : IInstalledAppScanner
{
    private static readonly string[] IgnoredDisplayNameSubstrings =
    [
        "Microsoft Visual C++", "Redistributable", ".NET Runtime", ".NET SDK", ".NET Desktop",
        "Windows SDK", "Update for ", "Security Update", "Hotfix", "Driver", "Runtime",
        "Enkrateia", "Riot Vanguard", "EasyAntiCheat", "BattlEye", "DirectX", "Vulkan"
    ];

    private static readonly string[] IgnoredExeSubstrings =
    [
        "unins", "setup", "install", "update", "updater", "crash", "helper", "msiexec",
        "cmd.exe", "powershell", "pwsh", "explorer", "notepad", "regedit", "rundll32", "conhost"
    ];

    private static readonly Regex ExePathInLnkAsciiRegex = new(
        @"[A-Za-z]:\\[^<>:""/|?*\x00-\x1F]+\.exe",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly InstalledAppScannerOptions _options;
    private readonly ILogger? _logger;

    public WindowsInstalledAppScanner(InstalledAppScannerOptions? options = null, ILogger? logger = null)
    {
        _options = options ?? new InstalledAppScannerOptions();
        _logger = logger;
    }

    public Task<IReadOnlyList<InstalledAppCandidate>> ScanInstalledDesktopAppsAsync(
        CancellationToken cancellationToken = default)
    {
        var candidates = new List<InstalledAppCandidate>();

        if (_options.ScanWindowsUninstallRegistry)
        {
            ScanUninstallHive(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", candidates, cancellationToken);
            ScanUninstallHive(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", candidates, cancellationToken);
            ScanUninstallHive(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", candidates, cancellationToken);
        }

        IReadOnlyList<string> startMenuDirs = _options.StartMenuDirectoriesOverride ?? GetDefaultStartMenuDirectories();
        foreach (string dir in startMenuDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanStartMenuShortcuts(dir, candidates, cancellationToken);
        }

        InstalledAppCandidate[] deduplicated = candidates
            .GroupBy(c => c.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => !string.IsNullOrEmpty(x.ExecutablePath)).First())
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Task.FromResult<IReadOnlyList<InstalledAppCandidate>>(deduplicated);
    }

    private void ScanUninstallHive(
        RegistryKey hive,
        string subKeyPath,
        List<InstalledAppCandidate> results,
        CancellationToken token)
    {
        try
        {
            using RegistryKey? root = hive.OpenSubKey(subKeyPath);
            if (root is null)
            {
                return;
            }

            foreach (string childName in root.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using RegistryKey? appKey = root.OpenSubKey(childName);
                    if (appKey is null)
                    {
                        continue;
                    }

                    if (appKey.GetValue("SystemComponent") is int sysComp && sysComp == 1)
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(appKey.GetValue("ParentKeyName") as string))
                    {
                        continue;
                    }

                    string? displayName = appKey.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName) || IsIgnoredDisplayName(displayName))
                    {
                        continue;
                    }

                    string? exePath = TryExtractExeFromRegistryValues(
                        appKey.GetValue("DisplayIcon") as string,
                        appKey.GetValue("InstallLocation") as string);

                    if (string.IsNullOrWhiteSpace(exePath))
                    {
                        continue;
                    }

                    string exeName = Path.GetFileName(exePath);
                    if (!IsAcceptableAppExe(exeName))
                    {
                        continue;
                    }

                    results.Add(new InstalledAppCandidate(
                        DisplayName: displayName.Trim(),
                        ExecutableName: exeName,
                        ExecutablePath: exePath,
                        Source: "WindowsRegistry",
                        IsGame: false,
                        IsValorant: BlockedAppRule.IsValorantExecutable(exeName)));
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Skipping unreadable Uninstall registry key {Key}.", subKeyPath);
        }
    }

    private static void ScanStartMenuShortcuts(
        string rootDir,
        List<InstalledAppCandidate> results,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return;
        }

        try
        {
            foreach (string lnkPath in Directory.EnumerateFiles(rootDir, "*.lnk", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string shortcutName = Path.GetFileNameWithoutExtension(lnkPath);
                if (IsIgnoredDisplayName(shortcutName))
                {
                    continue;
                }

                string? targetExe = TryExtractTargetExeFromLnkFile(lnkPath);
                if (string.IsNullOrWhiteSpace(targetExe))
                {
                    continue;
                }

                string exeName = Path.GetFileName(targetExe);
                if (!IsAcceptableAppExe(exeName))
                {
                    continue;
                }

                results.Add(new InstalledAppCandidate(
                    DisplayName: shortcutName.Trim(),
                    ExecutableName: exeName,
                    ExecutablePath: targetExe,
                    Source: "StartMenu",
                    IsGame: false,
                    IsValorant: BlockedAppRule.IsValorantExecutable(exeName)));
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Zero-COM managed .lnk target .exe extractor safe for Session 0 LocalSystem services.
    /// </summary>
    public static string? TryExtractTargetExeFromLnkFile(string lnkFilePath)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(lnkFilePath);
            if (bytes.Length < 76 || bytes[0] != 0x4C || bytes[1] != 0x00 || bytes[2] != 0x00 || bytes[3] != 0x00)
            {
                return null;
            }

            // Scan UTF-16LE first (Unicode paths in LinkInfo / StringData), then ASCII fallback
            string unicodeText = Encoding.Unicode.GetString(bytes);
            Match mUnicode = ExePathInLnkAsciiRegex.Match(unicodeText);
            if (mUnicode.Success)
            {
                return mUnicode.Value;
            }

            string asciiText = Encoding.ASCII.GetString(bytes);
            Match mAscii = ExePathInLnkAsciiRegex.Match(asciiText);
            return mAscii.Success ? mAscii.Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractExeFromRegistryValues(string? displayIcon, string? installLocation)
    {
        if (!string.IsNullOrWhiteSpace(displayIcon))
        {
            string cleaned = displayIcon.Trim();
            int commaIdx = cleaned.LastIndexOf(',');
            if (commaIdx > 0)
            {
                cleaned = cleaned[..commaIdx];
            }
            cleaned = cleaned.Trim().Trim('"');
            if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return cleaned;
            }
        }

        if (!string.IsNullOrWhiteSpace(installLocation))
        {
            string dir = installLocation.Trim().Trim('"');
            if (Directory.Exists(dir))
            {
                try
                {
                    FileInfo? topExe = new DirectoryInfo(dir)
                        .GetFiles("*.exe", SearchOption.TopDirectoryOnly)
                        .Where(f => IsAcceptableAppExe(f.Name))
                        .OrderByDescending(f => f.Length)
                        .FirstOrDefault();
                    return topExe?.FullName;
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private static bool IsIgnoredDisplayName(string name)
    {
        foreach (string sub in IgnoredDisplayNameSubstrings)
        {
            if (name.Contains(sub, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAcceptableAppExe(string exeName)
    {
        if (!IfeoAndWatchdogProcessBlocker.IsSafeBlockTarget(exeName))
        {
            return false;
        }

        foreach (string sub in IgnoredExeSubstrings)
        {
            if (exeName.Contains(sub, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<string> GetDefaultStartMenuDirectories()
    {
        var dirs = new List<string>();
        string commonStart = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Microsoft\Windows\Start Menu\Programs");
        if (Directory.Exists(commonStart))
        {
            dirs.Add(commonStart);
        }

        string userStart = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Start Menu\Programs");
        if (Directory.Exists(userStart) && !dirs.Contains(userStart, StringComparer.OrdinalIgnoreCase))
        {
            dirs.Add(userStart);
        }

        // When running as LocalSystem, also include interactive users' Start Menu folders
        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (string userDir in Directory.EnumerateDirectories(usersRoot))
                {
                    string candidate = Path.Combine(userDir, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs");
                    if (Directory.Exists(candidate) && !dirs.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    {
                        dirs.Add(candidate);
                    }
                }
            }
        }
        catch
        {
        }

        return dirs;
    }
}
