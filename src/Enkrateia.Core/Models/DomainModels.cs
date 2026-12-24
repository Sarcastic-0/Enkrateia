namespace Enkrateia.Core.Models;

/// <summary>
/// 4-tier environment classification used by the setup wizard and enforcement engine.
/// </summary>
public enum AppCategoryTier
{
    /// <summary>Tier 1: Productivity tools, IDEs, browsers, PDF readers, note-taking apps.</summary>
    StudyWhitelist = 1,

    /// <summary>Tier 2: Auto-detected and manually added games and game launchers.</summary>
    Game = 2,

    /// <summary>Tier 3: Social media and entertainment desktop apps and web domains.</summary>
    SocialEntertainment = 3,

    /// <summary>Tier 4: Permanent 24/7 nuclear domain blocklist loaded from blocklists/permanent/.</summary>
    PermanentNuclear = 4,

    /// <summary>Tier 5: Work &amp; Project productivity apps (IDEs, design tools, terminals) tracked separately from Study.</summary>
    WorkWhitelist = 5
}

/// <summary>
/// Active session operating mode for Enkrateia.
/// </summary>
public enum SessionMode
{
    /// <summary>Deep study mode: allows Study apps, blocks Games &amp; Social, supports Dopamine Breaks.</summary>
    Study = 1,

    /// <summary>Work / Project mode: allows Work &amp; Study apps, blocks Games &amp; Social, supports Dopamine Breaks.</summary>
    Work = 2,

    /// <summary>Timed Gaming mode: unlocks Games for the chosen duration while keeping 24/7 Permanent Blocklist active, then enforces 5-min HUD warning -> Hard Cut (or Valorant Match Grace).</summary>
    Gaming = 3
}

/// <summary>
/// Primary states of the Enkrateia study, dopamine break, and Valorant match-grace engine.
/// </summary>
public enum EnforcementState
{
    Idle = 0,
    StudyLocked = 1,
    DopamineBreak = 2,
    BreakEndingWarning = 3,
    MatchGracePeriod = 4
}

/// <summary>
/// Passive Vanguard-safe runtime state of Riot Valorant.
/// </summary>
public enum ValorantActivityState
{
    NotRunning = 0,
    LobbyOrMenu = 1,
    InMatch = 2,
    Unknown = 3
}

/// <summary>
/// Represents an executable rule in Tiers 1, 2, or 3.
/// </summary>
public sealed record BlockedAppRule(
    long Id,
    AppCategoryTier Tier,
    string DisplayName,
    string ExecutableName,
    string? ExecutablePath,
    string Source,
    bool IsValorant,
    bool IsEnabled,
    DateTimeOffset CreatedUtc)
{
    private static readonly HashSet<string> ValorantAndRiotRuntimeExes = new(StringComparer.OrdinalIgnoreCase)
    {
        Configuration.EnkrateiaPaths.ValorantExecutableName,
        "VALORANT.exe",
        "RiotClientServices.exe",
        "RiotClientUx.exe",
        "RiotClientUxRender.exe",
        "RiotClientCrashHandler.exe"
    };

    public static bool IsValorantExecutable(string executableName) =>
        string.Equals(
            Path.GetFileName(executableName.Trim()),
            Configuration.EnkrateiaPaths.ValorantExecutableName,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for VALORANT-Win64-Shipping.exe AND its Riot Client parent/runtime executables.
    /// Must be excluded from process-tree termination &amp; firewall blocks while MatchGracePeriod is active,
    /// because killing RiotClientServices.exe (entireProcessTree: true) immediately terminates active Valorant matches!
    /// </summary>
    public static bool IsValorantOrRiotRuntimeExecutable(string executableName) =>
        !string.IsNullOrWhiteSpace(executableName) &&
        ValorantAndRiotRuntimeExes.Contains(Path.GetFileName(executableName.Trim()));
}

/// <summary>
/// Represents a domain rule in Tier 3 (Social Media &amp; Entertainment).
/// Tier 4 Permanent domains are ingested directly from blocklists/permanent/.
/// </summary>
public sealed record DomainRule(
    long Id,
    AppCategoryTier Tier,
    string Domain,
    string? CategoryLabel,
    bool IsEnabled,
    DateTimeOffset CreatedUtc);

/// <summary>
/// Auto-detected installed game or launcher discovered by platform scanners.
/// </summary>
public sealed record DetectedGame(
    string DisplayName,
    string ExecutableName,
    string? ExecutablePath,
    string? InstallDirectory,
    string PlatformSource,
    bool IsValorant);
