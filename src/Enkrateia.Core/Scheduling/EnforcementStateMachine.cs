using Enkrateia.Core.Crypto;
using Enkrateia.Core.Models;

namespace Enkrateia.Core.Scheduling;

/// <summary>
/// Discrete OS enforcement actions emitted by EnforcementStateMachine transitions.
/// Executed by Enkrateia.Service via IProcessBlocker, INetworkBlocker, and IUserNotificationSink.
/// </summary>
[Flags]
public enum EnforcementActionFlags
{
    None = 0,

    /// <summary>Apply session hosts blocklist, DoH/Firewall hardening, and flush DNS.</summary>
    ApplySessionNetworkBlocks = 1 << 0,

    /// <summary>Remove ONLY session hosts blocklist (keeping PERMANENT intact), disable session DoH/Firewall rules, flush DNS.</summary>
    ClearSessionNetworkBlocks = 1 << 1,

    /// <summary>Force-terminate all blocked apps and non-Valorant games, and apply their IFEO launch blocks.</summary>
    BlockAndKillStandardAppsAndGames = 1 << 2,

    /// <summary>Force-terminate Valorant and apply Valorant IFEO launch block.</summary>
    BlockAndKillValorant = 1 << 3,

    /// <summary>Remove all session IFEO launch blocks (during Dopamine Break or clean 00:00:00 session completion).</summary>
    ClearAllAppLaunchBlocks = 1 << 4,

    /// <summary>Notify user that a Dopamine Break has started.</summary>
    NotifyBreakStarted = 1 << 5,

    /// <summary>Trigger the 05:00 (or warning entry) toast notification + subtle audio chime fallback.</summary>
    NotifyBreakWarningFiveMinuteMilestone = 1 << 6,

    /// <summary>Trigger the 01:00 final-minute toast notification + subtle audio chime fallback.</summary>
    NotifyBreakWarningOneMinuteMilestone = 1 << 7,

    /// <summary>Notify user that Hard Cut re-engaged Study Locked mode.</summary>
    NotifyHardCutLocked = 1 << 8,

    /// <summary>Notify user that Valorant Match Grace Period is active while all other distractions are locked.</summary>
    NotifyValorantGraceStarted = 1 << 9,

    /// <summary>Persist an updated encrypted session checkpoint to SQLite.</summary>
    PersistCheckpoint = 1 << 10,

    /// <summary>Delete the active session checkpoint and mark session completed cleanly in SQLite.</summary>
    CompleteAndClearCheckpoint = 1 << 11,

    /// <summary>Passcode rotated (10-minute CSPRNG rotation occurred).</summary>
    PasscodeRotated = 1 << 12
}

/// <summary>
/// Full deterministic evaluation snapshot returned on every state machine tick or transition.
/// </summary>
public sealed record StateEvaluationSnapshot(
    EnforcementState State,
    EnforcementState PreviousState,
    Guid? SessionId,
    int? CurrentBlockIndex,
    SessionBlock? CurrentBlock,
    TimeSpan RemainingInCurrentBlock,
    TimeSpan TotalRemainingInSession,
    TimeSpan TotalSessionDuration,
    LockoutStatus Lockout,
    bool ShowBreakWarningHud,
    TimeSpan BreakWarningCountdown,
    bool ShowValorantGraceBadge,
    TimeSpan ValorantGraceRemaining,
    ValorantActivityState ValorantState,
    EnforcementActionFlags Actions);

/// <summary>
/// Deterministic, OS-agnostic enforcement state machine governing:
/// - IDLE (only 24/7 Permanent Nuclear Blocklist active; settings &amp; blocklists editable)
/// - STUDY_LOCKED (all Tier 2 Games &amp; Tier 3 Social/Entertainment blocked; 10-min rotating AES-256/SHA-256 lock active)
/// - DOPAMINE_BREAK (Tier 2 &amp; Tier 3 unlocked; Tier 4 Permanent Nuclear Blocklist strictly remains blocked)
/// - BREAK_ENDING_WARNING (final Min(5m, 25% break) window: corner countdown HUD + 05:00 &amp; 01:00 Toast/Audio fallback)
/// - HARD_CUT -> MATCH_GRACE_PERIOD (exclusively when Valorant is actively In-Match at break end; pauses study clock so
///   grace time never steals study minutes; kills Valorant within &lt;= 5s of returning to Lobby/Menu or at 45m hard cap)
/// - Clean 00:00:00 recovery back to IDLE.
/// </summary>
public sealed class EnforcementStateMachine
{
    private readonly MonotonicSessionTimer _timer;
    private readonly RotatingLockoutEngine _lockoutEngine;
    private readonly object _sync = new();

    private EnforcementState _state = EnforcementState.Idle;
    private SessionPlan? _activePlan;
    private int _lastObservedBlockIndex = -1;

    // Tracks monotonic time spent inside MatchGracePeriod so overtime matches cannot consume scheduled Study minutes.
    private TimeSpan _accumulatedGraceHold = TimeSpan.Zero;
    private TimeSpan? _activeGraceStartedRawElapsed;
    private TimeSpan? _valorantLobbyDetectedRawElapsed;
    private int _consecutiveLobbyConfirmations;

    // Per-break-block milestone flags so 05:00 and 01:00 toast/chime fire at most once per break block.
    private int _fiveMinuteMilestoneFiredForBlock = -1;
    private int _oneMinuteMilestoneFiredForBlock = -1;

    public EnforcementStateMachine(
        MonotonicSessionTimer timer,
        RotatingLockoutEngine lockoutEngine)
    {
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _lockoutEngine = lockoutEngine ?? throw new ArgumentNullException(nameof(lockoutEngine));
    }

    public EnforcementState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Settings, blocklists, and session configuration can ONLY be modified while in IDLE.
    /// </summary>
    public bool CanModifyConfiguration
    {
        get
        {
            lock (_sync)
            {
                return _state == EnforcementState.Idle && !_lockoutEngine.IsLocked;
            }
        }
    }

    public SessionPlan? ActivePlan
    {
        get
        {
            lock (_sync)
            {
                return _activePlan;
            }
        }
    }

    /// <summary>
    /// Locks into a new multi-block Study &amp; Dopamine Break session from IDLE.
    /// </summary>
    public StateEvaluationSnapshot StartSession(
        Guid sessionId,
        SessionPlan plan,
        ValorantActivityState initialValorantState = ValorantActivityState.NotRunning)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));
        }

        lock (_sync)
        {
            if (_state != EnforcementState.Idle || _lockoutEngine.IsLocked)
            {
                throw new InvalidOperationException("Cannot start a new session while an active session is locked.");
            }

            _activePlan = plan;
            _accumulatedGraceHold = TimeSpan.Zero;
            _activeGraceStartedRawElapsed = null;
            _valorantLobbyDetectedRawElapsed = null;
            _consecutiveLobbyConfirmations = 0;
            _fiveMinuteMilestoneFiredForBlock = -1;
            _oneMinuteMilestoneFiredForBlock = -1;
            _lastObservedBlockIndex = -1;

            _timer.StartNew(sessionId, plan);
            LockoutStatus lockout = _lockoutEngine.Engage(sessionId, TimeSpan.Zero);

            SessionBlock firstBlock = plan.Blocks[0];
            _lastObservedBlockIndex = 0;

            EnforcementState previous = _state;
            EnforcementActionFlags actions = EnforcementActionFlags.PersistCheckpoint;

            if (firstBlock.Kind == SessionBlockKind.Study)
            {
                _state = EnforcementState.StudyLocked;
                actions |= EnforcementActionFlags.ApplySessionNetworkBlocks
                         | EnforcementActionFlags.BlockAndKillStandardAppsAndGames
                         | EnforcementActionFlags.BlockAndKillValorant;
            }
            else
            {
                _state = DetermineBreakSubState(firstBlock, firstBlock.Duration);
                actions |= EnforcementActionFlags.ClearSessionNetworkBlocks
                         | EnforcementActionFlags.ClearAllAppLaunchBlocks
                         | EnforcementActionFlags.NotifyBreakStarted;
            }

            return BuildSnapshot(
                previousState: previous,
                currentBlock: firstBlock,
                remainingInBlock: firstBlock.Duration,
                totalRemaining: plan.TotalPlannedDuration,
                lockout: lockout,
                isNonValorantBlockedAppRunning: false,
                valorantState: initialValorantState,
                rawElapsed: TimeSpan.Zero,
                actions: actions);
        }
    }

    /// <summary>
    /// Resumes an active session from an AES-256-GCM encrypted disk checkpoint (e.g., after a PC reboot mid-session).
    /// Immediately generates a fresh rotated CSPRNG passcode and re-applies OS enforcement for the remaining monotonic duration.
    /// </summary>
    public StateEvaluationSnapshot ResumeFromEncryptedCheckpoint(
        EncryptedSessionCheckpoint encryptedCheckpoint,
        ValorantActivityState currentValorantState = ValorantActivityState.NotRunning,
        bool isNonValorantBlockedAppRunning = false)
    {
        ArgumentNullException.ThrowIfNull(encryptedCheckpoint);

        lock (_sync)
        {
            SessionCheckpointPayload payload = _timer.ResumeFromEncryptedCheckpoint(encryptedCheckpoint);
            _activePlan = payload.Plan;
            _accumulatedGraceHold = TimeSpan.Zero;
            _activeGraceStartedRawElapsed = null;
            _valorantLobbyDetectedRawElapsed = null;
            _consecutiveLobbyConfirmations = 0;
            _fiveMinuteMilestoneFiredForBlock = -1;
            _oneMinuteMilestoneFiredForBlock = -1;
            _lastObservedBlockIndex = -1;

            TimeSpan rawElapsed = _timer.GetElapsed();
            _lockoutEngine.Engage(payload.SessionId, rawElapsed, payload.LockoutRotationIndex + 1);

            // Force re-evaluation at the resumed monotonic elapsed position and re-apply OS blocks unconditionally
            StateEvaluationSnapshot snapshot = EvaluateInternal(
                currentValorantState,
                isNonValorantBlockedAppRunning,
                forceReapplyCurrentStateBlocks: true);

            return snapshot;
        }
    }

    /// <summary>
    /// Evaluates a monotonic clock tick and updates state, 10-minute passcode rotation, 5-minute warning HUD/milestones,
    /// Hard Cut transitions, Valorant Match Grace Period, and clean 00:00:00 session completion.
    /// </summary>
    public StateEvaluationSnapshot EvaluateTick(
        ValorantActivityState valorantState,
        bool isNonValorantBlockedAppRunning)
    {
        lock (_sync)
        {
            return EvaluateInternal(valorantState, isNonValorantBlockedAppRunning, forceReapplyCurrentStateBlocks: false);
        }
    }

    public EncryptedSessionCheckpoint CreateCheckpoint()
    {
        lock (_sync)
        {
            TimeSpan rawElapsed = _timer.GetElapsed();
            LockoutStatus lockout = _lockoutEngine.GetStatus(rawElapsed);
            return _timer.CreateEncryptedCheckpoint(_state, _activeGraceStartedRawElapsed, lockout.RotationIndex);
        }
    }

    private StateEvaluationSnapshot EvaluateInternal(
        ValorantActivityState valorantState,
        bool isNonValorantBlockedAppRunning,
        bool forceReapplyCurrentStateBlocks)
    {
        EnforcementState previousState = _state;

        if (_activePlan is null || !_timer.IsRunning)
        {
            _state = EnforcementState.Idle;
            return BuildIdleSnapshot(previousState, valorantState, EnforcementActionFlags.None);
        }

        SessionPlan plan = _activePlan;
        TimeSpan rawElapsed = _timer.GetElapsed();
        EnforcementActionFlags actions = EnforcementActionFlags.None;

        if (_lockoutEngine.AdvanceAndRotateIfDue(rawElapsed, out LockoutStatus lockout))
        {
            actions |= EnforcementActionFlags.PasscodeRotated | EnforcementActionFlags.PersistCheckpoint;
        }

        // 1. Handle active Valorant Match Grace Period first (study timer is held so overtime matches don't steal study time)
        if (_state == EnforcementState.MatchGracePeriod && _activeGraceStartedRawElapsed.HasValue)
        {
            TimeSpan graceElapsed = rawElapsed - _activeGraceStartedRawElapsed.Value;
            if (graceElapsed < TimeSpan.Zero)
            {
                graceElapsed = TimeSpan.Zero;
            }

            bool graceEnded = false;

            if (valorantState == ValorantActivityState.NotRunning)
            {
                // Valorant already exited cleanly
                graceEnded = true;
            }
            else if (graceElapsed >= plan.ValorantGraceMaxDuration)
            {
                // Hard max cap reached (default 45m) -> force terminate Valorant immediately
                graceEnded = true;
            }
            else if (valorantState == ValorantActivityState.LobbyOrMenu)
            {
                // Fail-safe hysteresis: require at least 2 consecutive Lobby confirmations spanning >= ValorantLobbyKillDelay (5s)
                // so a single transient glitch can never abort an active match.
                _consecutiveLobbyConfirmations++;
                _valorantLobbyDetectedRawElapsed ??= rawElapsed;
                if (_consecutiveLobbyConfirmations >= 2 &&
                    rawElapsed - _valorantLobbyDetectedRawElapsed.Value >= plan.ValorantLobbyKillDelay)
                {
                    graceEnded = true;
                }
            }
            else
            {
                // Still InMatch or transient Unknown (e.g., temporary file-read IOException): reset lobby debounce and hold grace!
                _valorantLobbyDetectedRawElapsed = null;
                _consecutiveLobbyConfirmations = 0;
            }

            if (!graceEnded)
            {
                TimeSpan effectivePausedElapsed = rawElapsed - (_accumulatedGraceHold + graceElapsed);
                LocateBlock(plan, effectivePausedElapsed, out SessionBlock? heldBlock, out TimeSpan heldBlockRemaining, out TimeSpan heldTotalRemaining);

                return BuildSnapshot(
                    previousState: previousState,
                    currentBlock: heldBlock,
                    remainingInBlock: heldBlockRemaining,
                    totalRemaining: heldTotalRemaining,
                    lockout: lockout,
                    isNonValorantBlockedAppRunning: false,
                    valorantState: valorantState,
                    rawElapsed: rawElapsed,
                    actions: actions);
            }

            // Exit MatchGracePeriod: accumulate total grace hold duration and immediately lock & terminate Valorant!
            _accumulatedGraceHold += graceElapsed;
            _activeGraceStartedRawElapsed = null;
            _valorantLobbyDetectedRawElapsed = null;
            _consecutiveLobbyConfirmations = 0;
            actions |= EnforcementActionFlags.BlockAndKillValorant
                     | EnforcementActionFlags.NotifyHardCutLocked
                     | EnforcementActionFlags.PersistCheckpoint;
        }

        // 2. Compute schedule elapsed time (excluding any time paused inside MatchGracePeriod)
        TimeSpan effectiveElapsed = rawElapsed - _accumulatedGraceHold;
        if (effectiveElapsed < TimeSpan.Zero)
        {
            effectiveElapsed = TimeSpan.Zero;
        }

        // 3. Check if the entire scheduled session has naturally reached 00:00:00!
        if (!LocateBlock(plan, effectiveElapsed, out SessionBlock? activeBlock, out TimeSpan remainingInBlock, out TimeSpan totalRemaining)
            || activeBlock is null)
        {
            if (plan.Mode == SessionMode.Gaming)
            {
                // Timed Gaming session reached 00:00:00!
                // If Valorant is actively InMatch (and we haven't just exited MatchGracePeriod), grant Valorant Match Grace first!
                if (previousState != EnforcementState.MatchGracePeriod && valorantState == ValorantActivityState.InMatch)
                {
                    _state = EnforcementState.MatchGracePeriod;
                    _activeGraceStartedRawElapsed = rawElapsed;
                    _valorantLobbyDetectedRawElapsed = null;
                    actions |= EnforcementActionFlags.BlockAndKillStandardAppsAndGames
                             | EnforcementActionFlags.NotifyValorantGraceStarted
                             | EnforcementActionFlags.PersistCheckpoint;

                    return BuildSnapshot(
                        previousState: previousState,
                        currentBlock: null,
                        remainingInBlock: TimeSpan.Zero,
                        totalRemaining: TimeSpan.Zero,
                        lockout: lockout,
                        isNonValorantBlockedAppRunning: false,
                        valorantState: valorantState,
                        rawElapsed: rawElapsed,
                        actions: actions);
                }

                // Force-kill remaining running games (Hard Cut) and then transition cleanly to IDLE!
                return CompleteSessionCleanly(
                    previousState,
                    valorantState,
                    extraActions: actions
                                | EnforcementActionFlags.BlockAndKillStandardAppsAndGames
                                | EnforcementActionFlags.BlockAndKillValorant
                                | EnforcementActionFlags.NotifyHardCutLocked);
            }

            return CompleteSessionCleanly(previousState, valorantState, extraActions: actions);
        }

        bool blockChanged = activeBlock.Index != _lastObservedBlockIndex;
        SessionBlock? previousBlock = _lastObservedBlockIndex >= 0 && _lastObservedBlockIndex < plan.Blocks.Count
            ? plan.Blocks[_lastObservedBlockIndex]
            : null;
        _lastObservedBlockIndex = activeBlock.Index;

        // 4. Handle transitions into or within the active block
        if (activeBlock.Kind == SessionBlockKind.Study)
        {
            bool comingFromBreak = previousBlock?.Kind == SessionBlockKind.DopamineBreak && blockChanged;

            if (comingFromBreak)
            {
                // HARD_CUT Transition at 00:00 of Dopamine Break!
                // Immediately lock all Social Media/Entertainment domains and force-kill all non-Valorant games/apps.
                actions |= EnforcementActionFlags.ApplySessionNetworkBlocks
                         | EnforcementActionFlags.BlockAndKillStandardAppsAndGames
                         | EnforcementActionFlags.PersistCheckpoint;

                if (valorantState == ValorantActivityState.InMatch)
                {
                    // Enter Vanguard-safe Valorant Match Grace Period!
                    _state = EnforcementState.MatchGracePeriod;
                    _activeGraceStartedRawElapsed = rawElapsed;
                    _valorantLobbyDetectedRawElapsed = null;
                    actions |= EnforcementActionFlags.NotifyValorantGraceStarted;

                    return BuildSnapshot(
                        previousState: previousState,
                        currentBlock: activeBlock,
                        remainingInBlock: activeBlock.Duration,
                        totalRemaining: totalRemaining,
                        lockout: lockout,
                        isNonValorantBlockedAppRunning: false,
                        valorantState: valorantState,
                        rawElapsed: rawElapsed,
                        actions: actions);
                }

                // Valorant is NotRunning or in Lobby/Menu -> Kill immediately and enter STUDY_LOCKED
                _state = EnforcementState.StudyLocked;
                actions |= EnforcementActionFlags.BlockAndKillValorant
                         | EnforcementActionFlags.NotifyHardCutLocked;
            }
            else
            {
                _state = EnforcementState.StudyLocked;
                if (forceReapplyCurrentStateBlocks || blockChanged || previousState == EnforcementState.Idle)
                {
                    actions |= EnforcementActionFlags.ApplySessionNetworkBlocks
                             | EnforcementActionFlags.BlockAndKillStandardAppsAndGames
                             | EnforcementActionFlags.BlockAndKillValorant
                             | EnforcementActionFlags.PersistCheckpoint;
                }
            }
        }
        else
        {
            // Active block is a DOPAMINE_BREAK
            if (blockChanged || forceReapplyCurrentStateBlocks)
            {
                // Unlock Games & Social Media (Permanent 24/7 Nuclear Blocklist ALWAYS stays active in INetworkBlocker!)
                actions |= EnforcementActionFlags.ClearSessionNetworkBlocks
                         | EnforcementActionFlags.ClearAllAppLaunchBlocks
                         | EnforcementActionFlags.PersistCheckpoint;

                if (blockChanged)
                {
                    actions |= EnforcementActionFlags.NotifyBreakStarted;
                }
            }

            EnforcementState targetBreakState = DetermineBreakSubState(activeBlock, remainingInBlock);
            _state = targetBreakState;

            if (_state == EnforcementState.BreakEndingWarning && isNonValorantBlockedAppRunning)
            {
                // Fire 05:00 (warning window entry) toast + subtle audio chime fallback once per break block
                if (_fiveMinuteMilestoneFiredForBlock != activeBlock.Index)
                {
                    _fiveMinuteMilestoneFiredForBlock = activeBlock.Index;
                    actions |= EnforcementActionFlags.NotifyBreakWarningFiveMinuteMilestone;
                }

                // Fire 01:00 final-minute toast + subtle audio chime fallback once per break block
                if (remainingInBlock <= TimeSpan.FromMinutes(1) &&
                    _oneMinuteMilestoneFiredForBlock != activeBlock.Index)
                {
                    _oneMinuteMilestoneFiredForBlock = activeBlock.Index;
                    actions |= EnforcementActionFlags.NotifyBreakWarningOneMinuteMilestone;
                }
            }
        }

        return BuildSnapshot(
            previousState: previousState,
            currentBlock: activeBlock,
            remainingInBlock: remainingInBlock,
            totalRemaining: totalRemaining,
            lockout: lockout,
            isNonValorantBlockedAppRunning: isNonValorantBlockedAppRunning,
            valorantState: valorantState,
            rawElapsed: rawElapsed,
            actions: actions);
    }

    private StateEvaluationSnapshot CompleteSessionCleanly(
        EnforcementState previousState,
        ValorantActivityState valorantState,
        EnforcementActionFlags extraActions = EnforcementActionFlags.None)
    {
        _state = EnforcementState.Idle;
        _activePlan = null;
        _lastObservedBlockIndex = -1;
        _accumulatedGraceHold = TimeSpan.Zero;
        _activeGraceStartedRawElapsed = null;
        _valorantLobbyDetectedRawElapsed = null;
        _fiveMinuteMilestoneFiredForBlock = -1;
        _oneMinuteMilestoneFiredForBlock = -1;

        _timer.Stop();
        _lockoutEngine.ReleaseOnNaturalCompletion();

        EnforcementActionFlags cleanRecoveryActions =
            extraActions |
            EnforcementActionFlags.ClearSessionNetworkBlocks |
            EnforcementActionFlags.ClearAllAppLaunchBlocks |
            EnforcementActionFlags.CompleteAndClearCheckpoint;

        return BuildIdleSnapshot(previousState, valorantState, cleanRecoveryActions);
    }

    private static EnforcementState DetermineBreakSubState(SessionBlock breakBlock, TimeSpan remainingInBlock)
    {
        TimeSpan warningWindow = breakBlock.BreakWarningDuration;
        return remainingInBlock <= warningWindow && remainingInBlock > TimeSpan.Zero
            ? EnforcementState.BreakEndingWarning
            : EnforcementState.DopamineBreak;
    }

    private static bool LocateBlock(
        SessionPlan plan,
        TimeSpan effectiveElapsed,
        out SessionBlock? currentBlock,
        out TimeSpan remainingInBlock,
        out TimeSpan totalRemaining)
    {
        TimeSpan totalDuration = plan.TotalPlannedDuration;
        if (effectiveElapsed >= totalDuration)
        {
            currentBlock = null;
            remainingInBlock = TimeSpan.Zero;
            totalRemaining = TimeSpan.Zero;
            return false;
        }

        totalRemaining = totalDuration - effectiveElapsed;
        TimeSpan cursor = TimeSpan.Zero;

        foreach (SessionBlock block in plan.Blocks)
        {
            TimeSpan blockEnd = cursor + block.Duration;
            if (effectiveElapsed < blockEnd)
            {
                currentBlock = block;
                remainingInBlock = blockEnd - effectiveElapsed;
                return true;
            }
            cursor = blockEnd;
        }

        currentBlock = null;
        remainingInBlock = TimeSpan.Zero;
        totalRemaining = TimeSpan.Zero;
        return false;
    }

    private StateEvaluationSnapshot BuildSnapshot(
        EnforcementState previousState,
        SessionBlock? currentBlock,
        TimeSpan remainingInBlock,
        TimeSpan totalRemaining,
        LockoutStatus lockout,
        bool isNonValorantBlockedAppRunning,
        ValorantActivityState valorantState,
        TimeSpan rawElapsed,
        EnforcementActionFlags actions)
    {
        bool showWarningHud = _state == EnforcementState.BreakEndingWarning && isNonValorantBlockedAppRunning;
        TimeSpan warningCountdown = _state == EnforcementState.BreakEndingWarning ? remainingInBlock : TimeSpan.Zero;

        bool showGraceBadge = _state == EnforcementState.MatchGracePeriod;
        TimeSpan graceRemaining = TimeSpan.Zero;
        if (showGraceBadge && _activePlan is not null && _activeGraceStartedRawElapsed.HasValue)
        {
            TimeSpan graceElapsed = rawElapsed - _activeGraceStartedRawElapsed.Value;
            graceRemaining = _activePlan.ValorantGraceMaxDuration - graceElapsed;
            if (graceRemaining < TimeSpan.Zero)
            {
                graceRemaining = TimeSpan.Zero;
            }
        }

        return new StateEvaluationSnapshot(
            State: _state,
            PreviousState: previousState,
            SessionId: _timer.ActiveSessionId,
            CurrentBlockIndex: currentBlock?.Index,
            CurrentBlock: currentBlock,
            RemainingInCurrentBlock: remainingInBlock,
            TotalRemainingInSession: totalRemaining,
            TotalSessionDuration: _activePlan?.TotalPlannedDuration ?? TimeSpan.Zero,
            Lockout: lockout,
            ShowBreakWarningHud: showWarningHud,
            BreakWarningCountdown: warningCountdown,
            ShowValorantGraceBadge: showGraceBadge,
            ValorantGraceRemaining: graceRemaining,
            ValorantState: valorantState,
            Actions: actions);
    }

    private static StateEvaluationSnapshot BuildIdleSnapshot(
        EnforcementState previousState,
        ValorantActivityState valorantState,
        EnforcementActionFlags actions)
    {
        var unlocked = new LockoutStatus(false, null, 0, TimeSpan.Zero, Array.Empty<byte>(), Array.Empty<byte>());
        return new StateEvaluationSnapshot(
            State: EnforcementState.Idle,
            PreviousState: previousState,
            SessionId: null,
            CurrentBlockIndex: null,
            CurrentBlock: null,
            RemainingInCurrentBlock: TimeSpan.Zero,
            TotalRemainingInSession: TimeSpan.Zero,
            TotalSessionDuration: TimeSpan.Zero,
            Lockout: unlocked,
            ShowBreakWarningHud: false,
            BreakWarningCountdown: TimeSpan.Zero,
            ShowValorantGraceBadge: false,
            ValorantGraceRemaining: TimeSpan.Zero,
            ValorantState: valorantState,
            Actions: actions);
    }
}
