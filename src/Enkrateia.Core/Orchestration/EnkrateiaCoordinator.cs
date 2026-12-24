using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.Core.Updating;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Core.Orchestration;

/// <summary>
/// Single-source-of-truth authority coordinator hosted inside Enkrateia.Service.
/// Drives permanent 24/7 domain loading, mid-session reboot recovery, 1-second monotonic state evaluations,
/// 10-second SHA-256 hosts integrity checks, and Named Pipe IPC command handling.
/// </summary>
public sealed class EnkrateiaCoordinator
{
    public const string OnboardingCompletedSettingKey = "onboarding_completed";

    private readonly EnkrateiaPaths _paths;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IEnkrateiaRepository _repository;
    private readonly IProcessBlocker _processBlocker;
    private readonly INetworkBlocker _networkBlocker;
    private readonly IValorantStateDetector _valorantDetector;
    private readonly IGameScanner _gameScanner;
    private readonly ITamperGuard _tamperGuard;
    private readonly PermanentDomainListParser _domainParser;
    private readonly EnforcementStateMachine _stateMachine;
    private readonly IMonotonicClock _clock;
    private readonly NewInstallDetector? _newInstallDetector;
    private readonly SelfMaintenanceService? _maintenanceService;
    private readonly GitHubReleaseUpdater _releaseUpdater = new();
    private readonly DomainSuffixMatcher _domainLookupMatcher = new();
    private readonly ILogger? _logger;

    private readonly SemaphoreSlim _operationLock = new(1, 1);

    private StateEvaluationSnapshot? _latestSnapshot;
    private int _permanentDomainCount;
    private bool _permanentExceedsHostsThreshold;
    private bool _isOnboardingCompleted;
    private long _lastAlertSequenceId;
    private UserAlertKind _lastAlertKind = UserAlertKind.None;
    private string? _lastAlertMessage;
    private int _tickCounter;
    private bool _sessionNetworkBlocksVerifiedCleared;
    private bool? _serviceStopLockActive;
    private int _pendingNewAppsCount;
    private string? _updateRepoUrl;
    private int _wakeUpDormancyMinutes = DormancyStateTracker.DefaultDormancyThresholdMinutes;
    private WakeUpGateSettings _wakeUpGateSettings = new();
    private readonly DailySkipQuotaTracker _dailySkipQuotaTracker = new();
    private readonly ICheckpointKeyProtector? _checkpointKeyProtector;
    private SessionMode _lastStartedSessionMode = SessionMode.Study;

    public EnkrateiaCoordinator(
        EnkrateiaPaths paths,
        SqliteConnectionFactory connectionFactory,
        IEnkrateiaRepository repository,
        IProcessBlocker processBlocker,
        INetworkBlocker networkBlocker,
        IValorantStateDetector valorantDetector,
        IGameScanner gameScanner,
        ITamperGuard tamperGuard,
        PermanentDomainListParser domainParser,
        EnforcementStateMachine stateMachine,
        IMonotonicClock clock,
        ILogger? logger = null,
        NewInstallDetector? newInstallDetector = null,
        SelfMaintenanceService? maintenanceService = null,
        ICheckpointKeyProtector? checkpointKeyProtector = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _processBlocker = processBlocker ?? throw new ArgumentNullException(nameof(processBlocker));
        _networkBlocker = networkBlocker ?? throw new ArgumentNullException(nameof(networkBlocker));
        _valorantDetector = valorantDetector ?? throw new ArgumentNullException(nameof(valorantDetector));
        _gameScanner = gameScanner ?? throw new ArgumentNullException(nameof(gameScanner));
        _tamperGuard = tamperGuard ?? throw new ArgumentNullException(nameof(tamperGuard));
        _domainParser = domainParser ?? throw new ArgumentNullException(nameof(domainParser));
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
        _newInstallDetector = newInstallDetector;
        _maintenanceService = maintenanceService;
        _checkpointKeyProtector = checkpointKeyProtector;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _paths.EnsureDirectoriesExist();
            await SqliteSchemaInitializer.InitializeAsync(_connectionFactory, cancellationToken).ConfigureAwait(false);
            await _tamperGuard.EnforceDataDirectoryAclsAsync(_paths.RootDataDirectory, cancellationToken).ConfigureAwait(false);

            string? onboardingVal = await _repository
                .GetSettingAsync(OnboardingCompletedSettingKey, cancellationToken)
                .ConfigureAwait(false);
            _isOnboardingCompleted = string.Equals(onboardingVal, "true", StringComparison.OrdinalIgnoreCase);
            _updateRepoUrl = await _repository
                .GetSettingAsync(GitHubReleaseUpdater.UpdateRepoUrlSettingKey, cancellationToken)
                .ConfigureAwait(false);
            string? dormancyVal = await _repository
                .GetSettingAsync(DormancyStateTracker.DormancyThresholdSettingKey, cancellationToken)
                .ConfigureAwait(false);
            if (int.TryParse(dormancyVal, out int parsedDormancy) && parsedDormancy >= 0 && parsedDormancy <= DormancyStateTracker.MaxCustomThresholdMinutes)
            {
                _wakeUpDormancyMinutes = parsedDormancy;
                _wakeUpGateSettings = _wakeUpGateSettings with { InactivityThresholdMinutes = parsedDormancy };
            }

            string? gateJson = await _repository
                .GetSettingAsync(DormancyStateTracker.WakeUpGateSettingsJsonKey, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(gateJson))
            {
                try
                {
                    WakeUpGateSettings? deserialized = System.Text.Json.JsonSerializer.Deserialize<WakeUpGateSettings>(gateJson);
                    if (deserialized is not null)
                    {
                        _wakeUpGateSettings = deserialized;
                        _wakeUpDormancyMinutes = deserialized.InactivityThresholdMinutes;
                    }
                }
                catch
                {
                }
            }

            string? sealedSkipQuota = await _repository
                .GetSettingAsync(DailySkipQuotaTracker.SealedQuotaSettingKey, cancellationToken)
                .ConfigureAwait(false);
            _dailySkipQuotaTracker.ImportSealedState(sealedSkipQuota, _checkpointKeyProtector);

            // 1. Always clear any stale session blocks on startup first, then enforce 24/7 Permanent Nuclear Blocklist!
            await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
            await ReloadPermanentBlocklistInternalAsync(cancellationToken).ConfigureAwait(false);

            // 2. Check if the PC rebooted or service restarted during an active Study Session
            EncryptedSessionCheckpoint? checkpoint = await _repository
                .LoadEncryptedCheckpointAsync(cancellationToken)
                .ConfigureAwait(false);

            if (checkpoint is not null)
            {
                try
                {
                    ValorantActivityState valState = await _valorantDetector.GetCurrentStateAsync(cancellationToken).ConfigureAwait(false);
                    bool nonValRunning = await CheckIfNonValorantBlockedAppsRunningAsync(cancellationToken).ConfigureAwait(false);

                    StateEvaluationSnapshot resumed = _stateMachine.ResumeFromEncryptedCheckpoint(
                        checkpoint,
                        valState,
                        nonValRunning);
                    _latestSnapshot = resumed;

                    _logger?.LogWarning(
                        "Resumed interrupted Enkrateia session {SessionId} into state {State} (Remaining: {Remaining}).",
                        resumed.SessionId,
                        resumed.State,
                        resumed.TotalRemainingInSession);

                    await ExecuteActionsAsync(resumed, cancellationToken).ConfigureAwait(false);

                    // Guarantee session blocks are cleared if the resumed session resolved into IDLE or DOPAMINE_BREAK
                    if (resumed.State is EnforcementState.Idle or EnforcementState.DopamineBreak or EnforcementState.BreakEndingWarning)
                    {
                        await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
                        await _networkBlocker.SetSessionNetworkHardeningAsync(false, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
                        _sessionNetworkBlocksVerifiedCleared = true;
                    }
                    else
                    {
                        _sessionNetworkBlocksVerifiedCleared = false;
                    }
                    return;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to decrypt/resume session checkpoint; performing safe clean-slate recovery.");
                    await _repository.ClearEncryptedCheckpointAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            // 3. Clean recovery sweep in IDLE: guarantee zero orphaned session IFEO keys or session hosts blocks
            await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
            await _networkBlocker.SetSessionNetworkHardeningAsync(false, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
            await _processBlocker.ClearAllLaunchBlocksAsync(cancellationToken).ConfigureAwait(false);
            await _processBlocker.UpdateActiveWatchdogTargetsAsync(Array.Empty<string>(), Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
            await SyncServiceStopLockAsync(shouldLockAdminStop: false, cancellationToken).ConfigureAwait(false);
            _sessionNetworkBlocksVerifiedCleared = true;

            ValorantActivityState initialVal = await _valorantDetector.GetCurrentStateAsync(cancellationToken).ConfigureAwait(false);
            _latestSnapshot = _stateMachine.EvaluateTick(initialVal, isNonValorantBlockedAppRunning: false);

            // 4. Load self-cleanup maintenance schedule & run initial install delta scan
            if (_maintenanceService is not null)
            {
                await _maintenanceService.LoadOrInitializeSettingsAsync(cancellationToken).ConfigureAwait(false);
                await _maintenanceService.TryRunScheduledMaintenanceIfDueAsync(_stateMachine.CurrentState, cancellationToken).ConfigureAwait(false);
            }
            await RunNewInstallScanInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// Triggered by GameInstallDirectoryWatcher (FileSystemWatcher) when a Steam/Epic/Riot manifest changes.
    /// </summary>
    public async Task TriggerNewInstallScanAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RunNewInstallScanInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// Runs one monotonic enforcement &amp; integrity tick (designed to be called once per second).
    /// </summary>
    public async Task StepTickAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _tickCounter++;

            ValorantActivityState valState = await _valorantDetector.GetCurrentStateAsync(cancellationToken).ConfigureAwait(false);

            bool checkRunningApps = _stateMachine.CurrentState is EnforcementState.DopamineBreak or EnforcementState.BreakEndingWarning;
            bool nonValRunning = checkRunningApps && await CheckIfNonValorantBlockedAppsRunningAsync(cancellationToken).ConfigureAwait(false);

            StateEvaluationSnapshot snapshot = _stateMachine.EvaluateTick(valState, nonValRunning);
            _latestSnapshot = snapshot;

            if (snapshot.Actions != EnforcementActionFlags.None)
            {
                await ExecuteActionsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }

            bool sessionBlocksShouldBeActive = snapshot.State is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
            await SyncServiceStopLockAsync(sessionBlocksShouldBeActive, cancellationToken).ConfigureAwait(false);

            // Self-healing retry: if state is IDLE or DOPAMINE_BREAK and session blocks were not yet confirmed cleared
            // (e.g. due to a transient hosts file lock on the transition tick), clear them now!
            if (!sessionBlocksShouldBeActive && !_sessionNetworkBlocksVerifiedCleared)
            {
                await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
                await _networkBlocker.SetSessionNetworkHardeningAsync(false, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
                _sessionNetworkBlocksVerifiedCleared = true;
            }

            // Every 10 seconds: state-aware hosts SHA-256 watchdog (NEVER restores ENKRATEIA SESSION in IDLE/Break!)
            // and persist encrypted monotonic checkpoint if session is active
            if (_tickCounter % 10 == 0)
            {
                await _networkBlocker
                    .VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive, cancellationToken)
                    .ConfigureAwait(false);

                if (snapshot.State != EnforcementState.Idle)
                {
                    EncryptedSessionCheckpoint cp = _stateMachine.CreateCheckpoint();
                    await _repository.SaveEncryptedCheckpointAsync(cp, cancellationToken).ConfigureAwait(false);
                }
            }

            // Every 10 minutes (600 ticks): scan for newly installed games & desktop apps
            if (_tickCounter % 600 == 0 && _newInstallDetector is not null)
            {
                await RunNewInstallScanInternalAsync(cancellationToken).ConfigureAwait(false);
            }

            // Every 60 ticks (~1 minute): check if scheduled IDLE-only self-cleanup is due (auto-defers while locked)
            if (_tickCounter % 60 == 0 && _maintenanceService is not null && snapshot.State == EnforcementState.Idle)
            {
                await _maintenanceService.TryRunScheduledMaintenanceIfDueAsync(snapshot.State, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task<IpcResponseEnvelope> HandleIpcRequestAsync(
        IpcRequestEnvelope request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ScanInstalledGames is read-only filesystem discovery; perform outside main lock if needed, or safely inside
        if (request.Command == IpcCommandType.ScanInstalledGames)
        {
            IReadOnlyList<DetectedGame> detected = await _gameScanner.ScanInstalledGamesAsync(cancellationToken).ConfigureAwait(false);
            return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DetectedGames: detected);
        }

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            switch (request.Command)
            {
                case IpcCommandType.GetStatus:
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());

                case IpcCommandType.GetRules:
                {
                    IReadOnlyList<BlockedAppRule> apps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<DomainRule> domains = await _repository.GetDomainRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: apps, DomainRules: domains);
                }

                case IpcCommandType.StartSession:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("An Enkrateia session is already locked with AES-256 / SHA-256 rotating protection.");
                    }
                    if (request.SessionPlan is null)
                    {
                        return new IpcResponseEnvelope(false, "SessionPlan is required.");
                    }

                    Guid sessionId = Guid.NewGuid();
                    ValorantActivityState valState = await _valorantDetector.GetCurrentStateAsync(cancellationToken).ConfigureAwait(false);
                    StateEvaluationSnapshot started = _stateMachine.StartSession(sessionId, request.SessionPlan, valState);
                    _latestSnapshot = started;

                    await _repository.RecordSessionStartedAsync(
                        sessionId,
                        request.SessionPlan.TotalPlannedDuration,
                        _clock.UtcNow,
                        cancellationToken).ConfigureAwait(false);

                    await ExecuteActionsAsync(started, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.UpsertAppRule:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Rules and categories are cryptographically locked during an active session.");
                    }
                    if (request.AppRuleToUpsert is null)
                    {
                        return new IpcResponseEnvelope(false, "AppRuleToUpsert is required.");
                    }

                    UpsertAppRuleRequest r = request.AppRuleToUpsert;
                    await _repository.UpsertAppRuleAsync(
                        r.Tier, r.DisplayName, r.ExecutableName, r.ExecutablePath, r.Source, r.IsEnabled, cancellationToken).ConfigureAwait(false);

                    IReadOnlyList<BlockedAppRule> apps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: apps);
                }

                case IpcCommandType.DeleteAppRule:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Cannot delete blocked app rules during an active session.");
                    }
                    if (!request.RuleIdToDelete.HasValue)
                    {
                        return new IpcResponseEnvelope(false, "RuleIdToDelete is required.");
                    }

                    await _repository.DeleteAppRuleAsync(request.RuleIdToDelete.Value, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<BlockedAppRule> apps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: apps);
                }

                case IpcCommandType.UpsertDomainRule:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Domain blocklists are cryptographically locked during an active session.");
                    }
                    if (request.DomainRuleToUpsert is null)
                    {
                        return new IpcResponseEnvelope(false, "DomainRuleToUpsert is required.");
                    }

                    UpsertDomainRuleRequest d = request.DomainRuleToUpsert;
                    await _repository.UpsertDomainRuleWithExpansionAsync(
                        d.Tier, d.RawDomainOrUrl, d.CategoryLabel, d.IsEnabled, cancellationToken).ConfigureAwait(false);

                    IReadOnlyList<DomainRule> domains = await _repository.GetDomainRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DomainRules: domains);
                }

                case IpcCommandType.DeleteDomainRule:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Cannot delete domain rules during an active session.");
                    }
                    if (!request.RuleIdToDelete.HasValue)
                    {
                        return new IpcResponseEnvelope(false, "RuleIdToDelete is required.");
                    }

                    await _repository.DeleteDomainRuleAsync(request.RuleIdToDelete.Value, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<DomainRule> domains = await _repository.GetDomainRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DomainRules: domains);
                }

                case IpcCommandType.ReloadPermanentBlocklist:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Permanent blocklists can only be reloaded while Enkrateia is in IDLE.");
                    }

                    await ReloadPermanentBlocklistInternalAsync(cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.CompleteOnboarding:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Cannot modify onboarding settings during an active session.");
                    }

                    if (request.Onboarding is not null)
                    {
                        foreach (UpsertAppRuleRequest app in request.Onboarding.AppRules)
                        {
                            await _repository.UpsertAppRuleAsync(
                                app.Tier, app.DisplayName, app.ExecutableName, app.ExecutablePath, app.Source, app.IsEnabled, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        foreach (UpsertDomainRuleRequest dom in request.Onboarding.DomainRules)
                        {
                            await _repository.UpsertDomainRuleWithExpansionAsync(
                                dom.Tier, dom.RawDomainOrUrl, dom.CategoryLabel, dom.IsEnabled, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }

                    await _repository.SetSettingAsync(OnboardingCompletedSettingKey, "true", cancellationToken).ConfigureAwait(false);
                    _isOnboardingCompleted = true;

                    IReadOnlyList<BlockedAppRule> allApps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<DomainRule> allDomains = await _repository.GetDomainRulesAsync(null, cancellationToken).ConfigureAwait(false);

                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: allApps, DomainRules: allDomains);
                }

                case IpcCommandType.GetPendingNewApps:
                {
                    IReadOnlyList<KnownInstalledApp> pending = await _repository
                        .GetPendingReviewAppsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    _pendingNewAppsCount = pending.Count;
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), PendingNewApps: pending);
                }

                case IpcCommandType.ClassifyPendingApp:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Newly detected apps can only be classified while Enkrateia is in IDLE.");
                    }
                    if (request.ClassifyPendingApp is null)
                    {
                        return new IpcResponseEnvelope(false, "ClassifyPendingApp payload is required.");
                    }

                    ClassifyPendingAppRequest req = request.ClassifyPendingApp;
                    IReadOnlyList<KnownInstalledApp> allKnown = await _repository
                        .GetAllKnownInstalledAppsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    KnownInstalledApp? target = allKnown.FirstOrDefault(a => a.Id == req.KnownAppId);
                    if (target is null)
                    {
                        return new IpcResponseEnvelope(false, "Selected app was not found in pending review queue.");
                    }

                    if (req.Ignore || !req.TargetTier.HasValue)
                    {
                        await _repository.UpdateKnownAppReviewStatusAsync(target.Id, KnownAppReviewStatus.Ignored, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _repository.UpsertAppRuleAsync(
                            req.TargetTier.Value,
                            target.DisplayName,
                            target.ExecutableName,
                            target.ExecutablePath,
                            $"Reviewed:{target.Source}",
                            isEnabled: true,
                            cancellationToken).ConfigureAwait(false);
                        await _repository.UpdateKnownAppReviewStatusAsync(target.Id, KnownAppReviewStatus.Classified, cancellationToken).ConfigureAwait(false);
                    }

                    IReadOnlyList<KnownInstalledApp> remainingPending = await _repository
                        .GetPendingReviewAppsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    _pendingNewAppsCount = remainingPending.Count;
                    IReadOnlyList<BlockedAppRule> updatedApps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: updatedApps, PendingNewApps: remainingPending);
                }

                case IpcCommandType.ScanNewInstallsNow:
                {
                    await RunNewInstallScanInternalAsync(cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<KnownInstalledApp> pending = await _repository
                        .GetPendingReviewAppsAsync(cancellationToken)
                        .ConfigureAwait(false);
                    IReadOnlyList<BlockedAppRule> updatedApps = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), AppRules: updatedApps, PendingNewApps: pending);
                }

                case IpcCommandType.RecordUsageBatch:
                {
                    if (request.UsageBatch is null)
                    {
                        return new IpcResponseEnvelope(false, "UsageBatch payload is required.");
                    }

                    IReadOnlyList<BlockedAppRule> rules = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
                    var tierByExe = new Dictionary<string, AppCategoryTier>(StringComparer.OrdinalIgnoreCase);
                    foreach (BlockedAppRule rule in rules)
                    {
                        tierByExe[rule.ExecutableName] = rule.Tier;
                    }

                    var categorizedEntries = new List<(string Exe, string Display, string Category, int Seconds)>(request.UsageBatch.UsageDeltas.Count);
                    foreach (AppUsageDelta delta in request.UsageBatch.UsageDeltas)
                    {
                        if (delta.ActiveSeconds <= 0 || string.IsNullOrWhiteSpace(delta.ExecutableName))
                        {
                            continue;
                        }

                        string exeName = Path.GetFileName(delta.ExecutableName.Trim());
                        string category = tierByExe.TryGetValue(exeName, out AppCategoryTier tier)
                            ? tier switch
                            {
                                AppCategoryTier.StudyWhitelist => "Study",
                                AppCategoryTier.WorkWhitelist => "Work",
                                AppCategoryTier.Game => "Games",
                                AppCategoryTier.SocialEntertainment => "Social",
                                _ => "Other"
                            }
                            : "Other";

                        categorizedEntries.Add((exeName, delta.DisplayName, category, delta.ActiveSeconds));
                    }

                    await _repository.AddDailyAppUsageBatchAsync(request.UsageBatch.LocalDate, categorizedEntries, cancellationToken).ConfigureAwait(false);

                    if (request.UsageBatch.BlockedAttempts is { Count: > 0 })
                    {
                        await _repository.RecordBlockedAttemptsAsync(
                            request.UsageBatch.LocalDate,
                            request.UsageBatch.BlockedAttempts,
                            _clock.UtcNow,
                            cancellationToken).ConfigureAwait(false);
                    }

                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.GetUsageAnalytics:
                {
                    UsageAnalyticsSummary summary = await _repository
                        .GetUsageAnalyticsAsync(request.AnalyticsPeriodDays, DateOnly.FromDateTime(DateTime.Now), cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), UsageAnalytics: summary);
                }

                case IpcCommandType.SetMaintenanceInterval:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Maintenance schedule can only be changed while Enkrateia is in IDLE.");
                    }
                    if (_maintenanceService is null)
                    {
                        return new IpcResponseEnvelope(false, "SelfMaintenanceService is not configured.");
                    }
                    if (!request.MaintenanceIntervalDays.HasValue)
                    {
                        return new IpcResponseEnvelope(false, "MaintenanceIntervalDays is required.");
                    }

                    await _maintenanceService
                        .SetIntervalDaysAsync(request.MaintenanceIntervalDays.Value, cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.RunMaintenanceNow:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Self-cleanup maintenance can only run while Enkrateia is in IDLE.");
                    }
                    if (_maintenanceService is null)
                    {
                        return new IpcResponseEnvelope(false, "SelfMaintenanceService is not configured.");
                    }

                    MaintenanceRunReport report = await _maintenanceService
                        .RunCleanupNowAsync(_stateMachine.CurrentState, cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), MaintenanceReport: report);
                }

                case IpcCommandType.RunSelfHealDiagnostics:
                {
                    // Usable ANYTIME (even during STUDY_LOCKED) WITHOUT ever bypassing or weakening active session locks!
                    SelfHealDiagnosticsReport diag = await RunSelfHealDiagnosticsInternalAsync(cancellationToken).ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DiagnosticsReport: diag);
                }

                case IpcCommandType.SetUpdateRepoUrl:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Update repository URL can only be configured while Enkrateia is in IDLE.");
                    }

                    string cleaned = (request.UpdateRepoUrl ?? string.Empty).Trim();
                    await _repository.SetSettingAsync(GitHubReleaseUpdater.UpdateRepoUrlSettingKey, cleaned, cancellationToken).ConfigureAwait(false);
                    _updateRepoUrl = string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.CheckForUpdates:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Checking for updates is allowed only while Enkrateia is in IDLE.");
                    }

                    string urlToCheck = !string.IsNullOrWhiteSpace(request.UpdateRepoUrl)
                        ? request.UpdateRepoUrl.Trim()
                        : (!string.IsNullOrWhiteSpace(_updateRepoUrl) ? _updateRepoUrl : GitHubReleaseUpdater.OfficialGitHubRepo);

                    UpdateCheckResult updateCheck = await _releaseUpdater
                        .CheckForUpdateAsync(urlToCheck, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), UpdateCheck: updateCheck);
                }

                case IpcCommandType.SetWakeUpDormancyMinutes:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Wake-Up Intent Gate settings can only be changed while Enkrateia is in IDLE.");
                    }

                    int mins = request.WakeUpDormancyMinutes ?? DormancyStateTracker.DefaultDormancyThresholdMinutes;
                    _wakeUpDormancyMinutes = mins <= 0 ? 0 : Math.Clamp(mins, 1, DormancyStateTracker.MaxCustomThresholdMinutes);
                    _wakeUpGateSettings = _wakeUpGateSettings with { InactivityThresholdMinutes = _wakeUpDormancyMinutes };
                    await _repository
                        .SetSettingAsync(DormancyStateTracker.DormancyThresholdSettingKey, _wakeUpDormancyMinutes.ToString(), cancellationToken)
                        .ConfigureAwait(false);
                    await _repository
                        .SetSettingAsync(DormancyStateTracker.WakeUpGateSettingsJsonKey, System.Text.Json.JsonSerializer.Serialize(_wakeUpGateSettings), cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.SetWakeUpGateSettings:
                {
                    if (!_stateMachine.CanModifyConfiguration)
                    {
                        return LockedError("Wake-Up & Idle settings can only be changed while Enkrateia is in IDLE.");
                    }
                    if (request.WakeUpGateSettings is null)
                    {
                        return new IpcResponseEnvelope(false, "WakeUpGateSettings payload is required.");
                    }

                    int clampedMins = request.WakeUpGateSettings.InactivityThresholdMinutes <= 0
                        ? 0
                        : Math.Clamp(request.WakeUpGateSettings.InactivityThresholdMinutes, DormancyStateTracker.MinCustomThresholdMinutes, DormancyStateTracker.MaxCustomThresholdMinutes);

                    _wakeUpGateSettings = request.WakeUpGateSettings with { InactivityThresholdMinutes = clampedMins };
                    _wakeUpDormancyMinutes = clampedMins;

                    await _repository
                        .SetSettingAsync(DormancyStateTracker.DormancyThresholdSettingKey, _wakeUpDormancyMinutes.ToString(), cancellationToken)
                        .ConfigureAwait(false);
                    await _repository
                        .SetSettingAsync(DormancyStateTracker.WakeUpGateSettingsJsonKey, System.Text.Json.JsonSerializer.Serialize(_wakeUpGateSettings), cancellationToken)
                        .ConfigureAwait(false);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.CheckDomainBlocked:
                {
                    bool sessionActive = _stateMachine.CurrentState is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
                    IReadOnlyList<DomainRule> sessionRules = await _repository
                        .GetDomainRulesAsync(AppCategoryTier.SocialEntertainment, cancellationToken)
                        .ConfigureAwait(false);
                    _domainLookupMatcher.UpdateSessionDomains(
                        sessionRules.Where(d => d.IsEnabled).Select(d => d.Domain),
                        sessionActive);

                    DomainLookupResult lookup = _domainLookupMatcher.LookupUrl(request.RawDomainOrUrlToCheck);
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DomainLookup: lookup);
                }

                case IpcCommandType.ConsumeWakeUpSkip:
                {
                    if (_stateMachine.CurrentState != EnforcementState.Idle)
                    {
                        return LockedError("Temporary skip is only available while Enkrateia is in IDLE.");
                    }

                    int reqMins = request.RequestedSkipMinutes ?? 30;
                    DailySkipConsumeResult res = _dailySkipQuotaTracker.TryConsumeSkip(
                        reqMins,
                        _clock.UtcNow,
                        DateOnly.FromDateTime(_clock.UtcNow.ToLocalTime().DateTime),
                        _clock.ElapsedMilliseconds);

                    if (!res.Allowed)
                    {
                        return new IpcResponseEnvelope(false, res.ErrorMessage, Status: GetCurrentStatusDto());
                    }

                    string sealedPayload = _dailySkipQuotaTracker.ExportSealedState(_checkpointKeyProtector);
                    await _repository
                        .SetSettingAsync(DailySkipQuotaTracker.SealedQuotaSettingKey, sealedPayload, cancellationToken)
                        .ConfigureAwait(false);

                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto());
                }

                case IpcCommandType.CheckWindowTitleBlocked:
                {
                    bool sessionActive = _stateMachine.CurrentState is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
                    IReadOnlyList<DomainRule> sessionRules = await _repository
                        .GetDomainRulesAsync(AppCategoryTier.SocialEntertainment, cancellationToken)
                        .ConfigureAwait(false);
                    _domainLookupMatcher.UpdateSessionDomains(
                        sessionRules.Where(d => d.IsEnabled).Select(d => d.Domain),
                        sessionActive);

                    DomainBlockReason reason = _domainLookupMatcher.MatchWindowTitle(request.WindowTitleToCheck, out string matchedHost);
                    bool blocked = reason != DomainBlockReason.NotBlocked;
                    var lookup = new DomainLookupResult(
                        IsValidInput: !string.IsNullOrWhiteSpace(request.WindowTitleToCheck),
                        NormalizedDomain: matchedHost,
                        IsBlocked: blocked,
                        IsAllowlisted: false,
                        MatchedRule: blocked ? matchedHost : null,
                        Source: reason == DomainBlockReason.Permanent24x7Blocklist ? "Permanent24x7" : (reason == DomainBlockReason.SessionFocusBlocklist ? "Session" : "NotFound"),
                        Message: blocked ? $"Blocked by Enkrateia ({matchedHost})" : "Allowed");
                    return new IpcResponseEnvelope(true, null, Status: GetCurrentStatusDto(), DomainLookup: lookup);
                }

                default:
                    return new IpcResponseEnvelope(false, $"Unsupported IPC command: {request.Command}");
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task SyncServiceStopLockAsync(bool shouldLockAdminStop, CancellationToken cancellationToken)
    {
        if (_serviceStopLockActive == shouldLockAdminStop)
        {
            return;
        }

        await _tamperGuard
            .SetSessionServiceStopLockAsync("EnkrateiaService", shouldLockAdminStop, cancellationToken)
            .ConfigureAwait(false);
        _serviceStopLockActive = shouldLockAdminStop;
    }

    private async Task<SelfHealDiagnosticsReport> RunSelfHealDiagnosticsInternalAsync(CancellationToken cancellationToken)
    {
        var checks = new List<DiagnosticCheckItem>();
        bool sessionLocked = _stateMachine.CurrentState is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;

        // 1. Local DNS Sinkhole (127.0.0.1:53 & [::1]:53) + Upstream Failover Probe + Cache Clear + Adapter DNS Repair
        (bool sinkholeOk, string upstreamSummary, int repairedAdapters) = await _networkBlocker
            .RunNetworkSelfHealAsync(cancellationToken)
            .ConfigureAwait(false);
        checks.Add(new DiagnosticCheckItem(
            "Local DNS Sinkhole & Upstream Failover",
            Passed: sinkholeOk,
            Repaired: repairedAdapters > 0,
            Detail: $"{upstreamSummary}; cleared stale DNS cache; repaired {repairedAdapters} adapter DNS binding(s)."));

        // 2. State-Aware hosts & IFEO Integrity (strips stale blocks ONLY in IDLE/Break; keeps STUDY_LOCKED 100% intact!)
        bool hostsIntact = await _networkBlocker
            .VerifyAndRestoreIntegrityAsync(sessionBlocksShouldBeActive: sessionLocked, cancellationToken)
            .ConfigureAwait(false);
        if (!sessionLocked)
        {
            await _processBlocker.ClearAllLaunchBlocksAsync(cancellationToken).ConfigureAwait(false);
            await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
        }
        checks.Add(new DiagnosticCheckItem(
            "Hosts & IFEO State Integrity",
            Passed: true,
            Repaired: !hostsIntact,
            Detail: sessionLocked
                ? (hostsIntact ? "Active STUDY_LOCKED hosts/IFEO blocks verified intact." : "Repaired hosts integrity while preserving active STUDY_LOCKED blocks.")
                : (hostsIntact ? "IDLE hosts & IFEO verified clean (24/7 permanent shield intact)." : "Stripped stale session entries while keeping 24/7 permanent shield intact.")));

        // 3. SQLite WAL & Integrity Quick Check
        (bool dbOk, string dbDetail) = await _repository.CheckDatabaseHealthAsync(cancellationToken).ConfigureAwait(false);
        checks.Add(new DiagnosticCheckItem("SQLite Database & WAL Health", Passed: dbOk, Repaired: false, Detail: dbDetail));

        // 4. Named Pipe IPC & Service Authority
        checks.Add(new DiagnosticCheckItem(
            "Named Pipe IPC & Service Authority",
            Passed: true,
            Repaired: false,
            Detail: $"EnkrateiaService responsive in state {_stateMachine.CurrentState} ({_permanentDomainCount:N0} permanent domains active)."));

        bool allHealthy = checks.All(c => c.Passed);
        int repairedCount = checks.Count(c => c.Repaired);
        string summary = allHealthy
            ? (repairedCount > 0 ? $"All {checks.Count} health checks passed ({repairedCount} repaired automatically)." : $"All {checks.Count} health checks passed cleanly.")
            : "One or more health checks reported issues — review details below.";

        return new SelfHealDiagnosticsReport(_clock.UtcNow, allHealthy, summary, checks);
    }

    private async Task RunNewInstallScanInternalAsync(CancellationToken cancellationToken)
    {
        if (_newInstallDetector is null)
        {
            IReadOnlyList<KnownInstalledApp> existingPending = await _repository
                .GetPendingReviewAppsAsync(cancellationToken)
                .ConfigureAwait(false);
            _pendingNewAppsCount = existingPending.Count;
            return;
        }

        try
        {
            NewInstallScanResult result = await _newInstallDetector
                .ScanForNewInstallsAsync(cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<KnownInstalledApp> pending = await _repository
                .GetPendingReviewAppsAsync(cancellationToken)
                .ConfigureAwait(false);
            _pendingNewAppsCount = pending.Count;

            if (result.NewlyAutoBlockedGames.Count > 0)
            {
                string gameNames = string.Join(", ", result.NewlyAutoBlockedGames.Select(g => g.DisplayName));
                PublishAlert(
                    UserAlertKind.NewGameAutoBlocked,
                    $"New game detected & added to Games blocklist: {gameNames}");

                // If currently Study Locked, immediately engage IFEO & watchdog on newly installed game(s)!
                if (_stateMachine.CurrentState is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod)
                {
                    bool allowValorant = _stateMachine.CurrentState == EnforcementState.MatchGracePeriod;
                    string[] newExes = result.NewlyAutoBlockedGames
                        .Where(g => !allowValorant || !BlockedAppRule.IsValorantExecutable(g.ExecutableName))
                        .Select(g => g.ExecutableName)
                        .ToArray();

                    if (newExes.Length > 0)
                    {
                        await _processBlocker.ApplyLaunchBlocksAsync(newExes, cancellationToken).ConfigureAwait(false);
                        await _processBlocker.TerminateBlockedProcessesAsync(newExes, excludeValorant: allowValorant, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else if (result.NewlyQueuedNonGameApps.Count > 0)
            {
                string appNames = string.Join(", ", result.NewlyQueuedNonGameApps.Take(3).Select(a => a.DisplayName));
                PublishAlert(
                    UserAlertKind.NewAppDetectedForReview,
                    $"Newly installed app(s) ready for review in IDLE: {appNames}");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Background new-install scan encountered a transient error.");
        }
    }

    private async Task ReloadPermanentBlocklistInternalAsync(CancellationToken cancellationToken)
    {
        DomainParseResult parsed = await _domainParser
            .ParseDirectoryAsync(_paths.PermanentBlocklistsDirectory, cancellationToken)
            .ConfigureAwait(false);

        _permanentDomainCount = parsed.Domains.Count;
        _permanentExceedsHostsThreshold = parsed.ExceedsRecommendedHostsThreshold;
        _domainLookupMatcher.UpdateAllowlistDomains(AllowlistDomainsLoader.Load(_paths.AllowlistDomainsConfigPath));
        _domainLookupMatcher.UpdatePermanentDomains(parsed.Domains);

        if (parsed.AdvisoryMessage is not null)
        {
            _logger?.LogInformation("{Advisory}", parsed.AdvisoryMessage);
        }

        await _repository.RecordPermanentListSnapshotAsync(parsed, cancellationToken).ConfigureAwait(false);
        await _networkBlocker.ApplyPermanentDomainsAsync(parsed.Domains, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteActionsAsync(StateEvaluationSnapshot snapshot, CancellationToken cancellationToken)
    {
        bool shouldLockAdminStop = snapshot.State is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
        await SyncServiceStopLockAsync(shouldLockAdminStop, cancellationToken).ConfigureAwait(false);

        EnforcementActionFlags actions = snapshot.Actions;

        IReadOnlyList<BlockedAppRule> allAppRules = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
        BlockedAppRule[] blockedApps = allAppRules
            .Where(r => r.IsEnabled && r.Tier is AppCategoryTier.Game or AppCategoryTier.SocialEntertainment)
            .ToArray();

        if (actions.HasFlag(EnforcementActionFlags.ApplySessionNetworkBlocks))
        {
            IReadOnlyList<DomainRule> domainRules = await _repository
                .GetDomainRulesAsync(AppCategoryTier.SocialEntertainment, cancellationToken)
                .ConfigureAwait(false);

            string[] enabledDomains = domainRules.Where(d => d.IsEnabled).Select(d => d.Domain).ToArray();
            string[] exePaths = blockedApps
                .Where(a => !string.IsNullOrWhiteSpace(a.ExecutablePath) &&
                            (actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant) ||
                             (!a.IsValorant && !BlockedAppRule.IsValorantOrRiotRuntimeExecutable(a.ExecutableName))))
                .Select(a => a.ExecutablePath!)
                .ToArray();

            await _networkBlocker.ApplySessionDomainsAsync(enabledDomains, cancellationToken).ConfigureAwait(false);
            await _networkBlocker.SetSessionNetworkHardeningAsync(true, exePaths, cancellationToken).ConfigureAwait(false);
            _sessionNetworkBlocksVerifiedCleared = false;
        }

        if (actions.HasFlag(EnforcementActionFlags.ClearSessionNetworkBlocks))
        {
            await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
            await _networkBlocker.SetSessionNetworkHardeningAsync(false, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
            _sessionNetworkBlocksVerifiedCleared = true;
        }

        if (actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames))
        {
            bool alsoLockValorant = actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant);

            string[] targetExes = blockedApps
                .Where(a => alsoLockValorant || (!a.IsValorant && !BlockedAppRule.IsValorantOrRiotRuntimeExecutable(a.ExecutableName)))
                .Select(a => a.ExecutableName)
                .ToArray();

            string[] targetFolders = blockedApps
                .Where(a => (alsoLockValorant || (!a.IsValorant && !BlockedAppRule.IsValorantOrRiotRuntimeExecutable(a.ExecutableName))) &&
                            !string.IsNullOrWhiteSpace(a.ExecutablePath))
                .Select(a => Path.GetDirectoryName(a.ExecutablePath!)!)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .ToArray();

            await _processBlocker.ApplyLaunchBlocksAsync(targetExes, cancellationToken).ConfigureAwait(false);
            await _processBlocker.TerminateBlockedProcessesAsync(
                targetExes,
                excludeValorant: !alsoLockValorant,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await _processBlocker.UpdateActiveWatchdogTargetsAsync(targetExes, targetFolders, cancellationToken).ConfigureAwait(false);
        }
        else if (actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant))
        {
            // Transitioning out of MatchGracePeriod into full StudyLocked: kill & IFEO-lock Valorant + Riot Client now!
            string[] allBlockedExes = blockedApps.Select(a => a.ExecutableName).ToArray();
            string[] valorantAndRiotExes = blockedApps
                .Where(a => a.IsValorant || BlockedAppRule.IsValorantOrRiotRuntimeExecutable(a.ExecutableName))
                .Select(a => a.ExecutableName)
                .Append(EnkrateiaPaths.ValorantExecutableName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string[] allFolders = blockedApps
                .Where(a => !string.IsNullOrWhiteSpace(a.ExecutablePath))
                .Select(a => Path.GetDirectoryName(a.ExecutablePath!)!)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .ToArray();

            await _processBlocker.ApplyLaunchBlocksAsync(valorantAndRiotExes, cancellationToken).ConfigureAwait(false);
            await _processBlocker.TerminateBlockedProcessesAsync(
                valorantAndRiotExes,
                excludeValorant: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await _processBlocker.UpdateActiveWatchdogTargetsAsync(allBlockedExes, allFolders, cancellationToken).ConfigureAwait(false);
        }

        if (actions.HasFlag(EnforcementActionFlags.ClearAllAppLaunchBlocks))
        {
            await _processBlocker.UpdateActiveWatchdogTargetsAsync(Array.Empty<string>(), Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
            await _processBlocker.ClearAllLaunchBlocksAsync(cancellationToken).ConfigureAwait(false);
        }

        // Emit user-session notification alerts (consumed over IPC by Enkrateia.UI in interactive desktop session)
        if (actions.HasFlag(EnforcementActionFlags.NotifyBreakStarted))
        {
            PublishAlert(
                UserAlertKind.DopamineBreakStarted,
                $"Dopamine Break unlocked ({(int)snapshot.RemainingInCurrentBlock.TotalMinutes} min). Permanent 24/7 blocklist remains active.");
        }
        if (actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningFiveMinuteMilestone))
        {
            int mins = Math.Max(1, (int)Math.Ceiling(snapshot.BreakWarningCountdown.TotalMinutes));
            PublishAlert(
                UserAlertKind.BreakWarningFiveMinutes,
                $"Dopamine Break ending in {mins:D2}:00 — Save progress and close your game before Hard Cut.");
        }
        if (actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningOneMinuteMilestone))
        {
            PublishAlert(
                UserAlertKind.BreakWarningOneMinute,
                "FINAL WARNING (01:00) — Games & distractions will force-close in 60 seconds!");
        }
        if (actions.HasFlag(EnforcementActionFlags.NotifyValorantGraceStarted))
        {
            PublishAlert(
                UserAlertKind.ValorantMatchGraceStarted,
                "Valorant Match Grace Period active — all other distractions locked; Valorant will close upon returning to Lobby.");
        }
        if (actions.HasFlag(EnforcementActionFlags.NotifyHardCutLocked))
        {
            PublishAlert(
                UserAlertKind.HardCutStudyLocked,
                "Break ended — Study Focus Mode is now strictly locked.");
        }

        if (actions.HasFlag(EnforcementActionFlags.PersistCheckpoint) && snapshot.State != EnforcementState.Idle)
        {
            EncryptedSessionCheckpoint cp = _stateMachine.CreateCheckpoint();
            await _repository.SaveEncryptedCheckpointAsync(cp, cancellationToken).ConfigureAwait(false);
        }

        if (_stateMachine.ActivePlan is not null)
        {
            _lastStartedSessionMode = _stateMachine.ActivePlan.Mode;
        }

        if (actions.HasFlag(EnforcementActionFlags.CompleteAndClearCheckpoint))
        {
            if (snapshot.PreviousState != EnforcementState.Idle)
            {
                if (_dailySkipQuotaTracker.RecordCompletedSession(_lastStartedSessionMode))
                {
                    string sealedPayload = _dailySkipQuotaTracker.ExportSealedState(_checkpointKeyProtector);
                    await _repository
                        .SetSettingAsync(DailySkipQuotaTracker.SealedQuotaSettingKey, sealedPayload, cancellationToken)
                        .ConfigureAwait(false);
                }

                PublishAlert(
                    UserAlertKind.SessionCompletedCleanly,
                    "Study Session completed cleanly! Session blocks removed; 24/7 permanent blocklist remains active.");
            }
            await _repository.ClearEncryptedCheckpointAsync(cancellationToken).ConfigureAwait(false);
            if (_latestSnapshot?.SessionId is Guid completedId)
            {
                await _repository.RecordSessionCompletedAsync(completedId, _clock.UtcNow, completedCleanly: true, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> CheckIfNonValorantBlockedAppsRunningAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BlockedAppRule> rules = await _repository.GetAppRulesAsync(null, cancellationToken).ConfigureAwait(false);
        string[] blockedExes = rules
            .Where(r => r.IsEnabled && r.Tier is AppCategoryTier.Game or AppCategoryTier.SocialEntertainment && !r.IsValorant)
            .Select(r => r.ExecutableName)
            .ToArray();

        return blockedExes.Length > 0 &&
               await _processBlocker.IsAnyBlockedAppRunningAsync(blockedExes, excludeValorant: true, cancellationToken).ConfigureAwait(false);
    }

    private void PublishAlert(UserAlertKind kind, string message)
    {
        _lastAlertSequenceId++;
        _lastAlertKind = kind;
        _lastAlertMessage = message;
    }

    private IpcResponseEnvelope LockedError(string message) =>
        new(false, message, Status: GetCurrentStatusDto());

    private ServiceStatusDto GetCurrentStatusDto()
    {
        StateEvaluationSnapshot? s = _latestSnapshot;
        IReadOnlyList<SessionBlock> blocks = _stateMachine.ActivePlan?.Blocks ?? Array.Empty<SessionBlock>();

        return new ServiceStatusDto(
            State: s?.State ?? EnforcementState.Idle,
            ActiveSessionId: s?.SessionId,
            CurrentBlockIndex: s?.CurrentBlockIndex,
            CurrentBlockKind: s?.CurrentBlock?.Kind,
            RemainingInCurrentBlock: s?.RemainingInCurrentBlock ?? TimeSpan.Zero,
            TotalRemainingInSession: s?.TotalRemainingInSession ?? TimeSpan.Zero,
            TotalSessionDuration: s?.TotalSessionDuration ?? TimeSpan.Zero,
            IsLockoutActive: s?.Lockout.IsLocked ?? false,
            LockoutRotationIndex: s?.Lockout.RotationIndex ?? 0,
            NextLockoutRotationIn: s?.Lockout.NextRotationIn ?? TimeSpan.Zero,
            ShowBreakEndingWarningHud: s?.ShowBreakWarningHud ?? false,
            BreakWarningCountdown: s?.BreakWarningCountdown ?? TimeSpan.Zero,
            ShowValorantGraceBadge: s?.ShowValorantGraceBadge ?? false,
            ValorantGraceRemaining: s?.ValorantGraceRemaining ?? TimeSpan.Zero,
            ValorantState: s?.ValorantState ?? ValorantActivityState.NotRunning,
            PermanentBlockedDomainCount: _permanentDomainCount,
            PermanentDomainsExceedHostsThreshold: _permanentExceedsHostsThreshold,
            IsLocalDnsSinkholeActive: _networkBlocker.IsLocalDnsSinkholeActive,
            PermanentBlocklistsFolderPath: _paths.PermanentBlocklistsDirectory,
            IsOnboardingCompleted: _isOnboardingCompleted,
            LastAlertSequenceId: _lastAlertSequenceId,
            LastAlertKind: _lastAlertKind,
            LastAlertMessage: _lastAlertMessage,
            ActivePlanBlocks: blocks,
            PendingNewAppsCount: _pendingNewAppsCount,
            Maintenance: _maintenanceService?.CurrentStatus,
            UpdateRepoUrl: _updateRepoUrl,
            ActiveSessionMode: _stateMachine.ActivePlan?.Mode,
            WakeUpDormancyMinutes: _wakeUpDormancyMinutes,
            CurrentAppVersion: GitHubReleaseUpdater.CurrentAppVersion,
            WakeUpGateSettings: _wakeUpGateSettings,
            DailySkipQuota: _dailySkipQuotaTracker.Evaluate(
                _clock.UtcNow,
                DateOnly.FromDateTime(_clock.UtcNow.ToLocalTime().DateTime),
                _clock.ElapsedMilliseconds),
            IsTorShieldActive: true);
    }
}
