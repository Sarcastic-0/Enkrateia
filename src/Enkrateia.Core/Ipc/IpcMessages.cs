using Enkrateia.Core.Models;

namespace Enkrateia.Core.Ipc;

/// <summary>
/// Named Pipe IPC operations between Enkrateia.UI (unprivileged client) and Enkrateia.Service (LocalSystem authority).
/// </summary>
public enum IpcCommandType
{
    GetStatus = 1,
    GetRules = 2,
    StartSession = 3,
    UpsertAppRule = 4,
    DeleteAppRule = 5,
    UpsertDomainRule = 6,
    DeleteDomainRule = 7,
    ReloadPermanentBlocklist = 8,
    ScanInstalledGames = 9,
    CompleteOnboarding = 10,
    GetPendingNewApps = 11,
    ClassifyPendingApp = 12,
    ScanNewInstallsNow = 13,
    RecordUsageBatch = 14,
    GetUsageAnalytics = 15,
    SetMaintenanceInterval = 16,
    RunMaintenanceNow = 17,
    RunSelfHealDiagnostics = 18,
    SetUpdateRepoUrl = 19,
    CheckForUpdates = 20,
    SetWakeUpDormancyMinutes = 21,
    CheckDomainBlocked = 22,
    SetWakeUpGateSettings = 23,
    ConsumeWakeUpSkip = 24,
    CheckWindowTitleBlocked = 25
}

/// <summary>
/// Discrete user-session notification events emitted by Enkrateia.Service (Session 0)
/// so Enkrateia.UI (Interactive Desktop Session) can trigger audio chimes and desktop toast notifications.
/// </summary>
public enum UserAlertKind
{
    None = 0,
    DopamineBreakStarted = 1,
    BreakWarningFiveMinutes = 2,
    BreakWarningOneMinute = 3,
    HardCutStudyLocked = 4,
    ValorantMatchGraceStarted = 5,
    SessionCompletedCleanly = 6,
    NewGameAutoBlocked = 7,
    NewAppDetectedForReview = 8
}

/// <summary>
/// Authoritative live snapshot returned by Enkrateia.Service to Enkrateia.UI and the 5-Minute HUD Overlay.
/// Notice the rotating passcode itself is NEVER included in any IPC payload.
/// </summary>
public sealed record ServiceStatusDto(
    EnforcementState State,
    Guid? ActiveSessionId,
    int? CurrentBlockIndex,
    SessionBlockKind? CurrentBlockKind,
    TimeSpan RemainingInCurrentBlock,
    TimeSpan TotalRemainingInSession,
    TimeSpan TotalSessionDuration,
    bool IsLockoutActive,
    int LockoutRotationIndex,
    TimeSpan NextLockoutRotationIn,
    bool ShowBreakEndingWarningHud,
    TimeSpan BreakWarningCountdown,
    bool ShowValorantGraceBadge,
    TimeSpan ValorantGraceRemaining,
    ValorantActivityState ValorantState,
    int PermanentBlockedDomainCount,
    bool PermanentDomainsExceedHostsThreshold,
    bool IsLocalDnsSinkholeActive,
    string PermanentBlocklistsFolderPath,
    bool IsOnboardingCompleted,
    long LastAlertSequenceId,
    UserAlertKind LastAlertKind,
    string? LastAlertMessage,
    IReadOnlyList<SessionBlock> ActivePlanBlocks,
    int PendingNewAppsCount = 0,
    MaintenanceStatusDto? Maintenance = null,
    string? UpdateRepoUrl = null,
    SessionMode? ActiveSessionMode = null,
    int WakeUpDormancyMinutes = 45,
    string CurrentAppVersion = "3.4.1",
    WakeUpGateSettings? WakeUpGateSettings = null,
    DailySkipQuotaStatus? DailySkipQuota = null,
    bool IsTorShieldActive = true);

public sealed record ClassifyPendingAppRequest(
    long KnownAppId,
    AppCategoryTier? TargetTier,
    bool Ignore = false);

public sealed record UsageBatchSubmission(
    string LocalDate,
    IReadOnlyList<AppUsageDelta> UsageDeltas,
    IReadOnlyList<BlockedAttemptDelta>? BlockedAttempts = null);

public sealed record UpsertAppRuleRequest(
    AppCategoryTier Tier,
    string DisplayName,
    string ExecutableName,
    string? ExecutablePath,
    string Source = "Manual",
    bool IsEnabled = true);

public sealed record UpsertDomainRuleRequest(
    AppCategoryTier Tier,
    string RawDomainOrUrl,
    string? CategoryLabel = null,
    bool IsEnabled = true);

public sealed record OnboardingSubmission(
    IReadOnlyList<UpsertAppRuleRequest> AppRules,
    IReadOnlyList<UpsertDomainRuleRequest> DomainRules);

public sealed record IpcRequestEnvelope(
    IpcCommandType Command,
    SessionPlan? SessionPlan = null,
    UpsertAppRuleRequest? AppRuleToUpsert = null,
    UpsertDomainRuleRequest? DomainRuleToUpsert = null,
    long? RuleIdToDelete = null,
    OnboardingSubmission? Onboarding = null,
    ClassifyPendingAppRequest? ClassifyPendingApp = null,
    UsageBatchSubmission? UsageBatch = null,
    int AnalyticsPeriodDays = 1,
    int? MaintenanceIntervalDays = null,
    string? UpdateRepoUrl = null,
    int? WakeUpDormancyMinutes = null,
    string? RawDomainOrUrlToCheck = null,
    WakeUpGateSettings? WakeUpGateSettings = null,
    int? RequestedSkipMinutes = null,
    string? WindowTitleToCheck = null);

public sealed record IpcResponseEnvelope(
    bool Success,
    string? ErrorMessage,
    ServiceStatusDto? Status = null,
    IReadOnlyList<DetectedGame>? DetectedGames = null,
    IReadOnlyList<BlockedAppRule>? AppRules = null,
    IReadOnlyList<DomainRule>? DomainRules = null,
    IReadOnlyList<KnownInstalledApp>? PendingNewApps = null,
    UsageAnalyticsSummary? UsageAnalytics = null,
    MaintenanceRunReport? MaintenanceReport = null,
    SelfHealDiagnosticsReport? DiagnosticsReport = null,
    UpdateCheckResult? UpdateCheck = null,
    DomainLookupResult? DomainLookup = null);
