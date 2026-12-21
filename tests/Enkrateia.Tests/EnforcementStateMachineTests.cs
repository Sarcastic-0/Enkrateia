using Enkrateia.Core.Crypto;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Xunit;

namespace Enkrateia.Tests;

public sealed class EnforcementStateMachineTests
{
    private static (FakeMonotonicClock Clock, EnforcementStateMachine Machine) CreateHarness()
    {
        var clock = new FakeMonotonicClock();
        var protector = new InMemoryCheckpointKeyProtector();
        var timer = new MonotonicSessionTimer(clock, protector);
        var lockout = new RotatingLockoutEngine(TimeSpan.FromMinutes(10));
        var machine = new EnforcementStateMachine(timer, lockout);
        return (clock, machine);
    }

    [Fact]
    public void FullFourHourPlan_EnforcesStudyBreakFiveMinuteHudAndCleanRecovery()
    {
        (FakeMonotonicClock clock, EnforcementStateMachine machine) = CreateHarness();

        // Exact specification example: 90m Study -> 20m Break -> 90m Study -> 20m Break -> 20m Study (240m = 4 hours)
        SessionPlan plan = SessionPlan.CreateCyclic(
            studyDuration: TimeSpan.FromMinutes(90),
            breakDuration: TimeSpan.FromMinutes(20),
            cycles: 2,
            trailingStudyDuration: TimeSpan.FromMinutes(20));

        Assert.Equal(TimeSpan.FromHours(4), plan.TotalPlannedDuration);
        Assert.Equal(5, plan.Blocks.Count);
        Assert.True(machine.CanModifyConfiguration);

        // Start session -> STUDY_LOCKED
        StateEvaluationSnapshot start = machine.StartSession(Guid.NewGuid(), plan);
        Assert.Equal(EnforcementState.StudyLocked, start.State);
        Assert.False(machine.CanModifyConfiguration);
        Assert.True(start.Actions.HasFlag(EnforcementActionFlags.ApplySessionNetworkBlocks));
        Assert.True(start.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.True(start.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // Advance 90m -> enters first 20m DOPAMINE_BREAK
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(90));
        StateEvaluationSnapshot breakStart = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.DopamineBreak, breakStart.State);
        Assert.False(breakStart.ShowBreakWarningHud);
        Assert.True(breakStart.Actions.HasFlag(EnforcementActionFlags.ClearSessionNetworkBlocks));
        Assert.True(breakStart.Actions.HasFlag(EnforcementActionFlags.ClearAllAppLaunchBlocks));
        Assert.True(breakStart.Actions.HasFlag(EnforcementActionFlags.NotifyBreakStarted));

        // Advance 15m into 20m break (05:00 remaining) with non-Valorant game running -> BREAK_ENDING_WARNING + HUD + 05:00 chime
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(15));
        StateEvaluationSnapshot fiveMinWarn = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.BreakEndingWarning, fiveMinWarn.State);
        Assert.True(fiveMinWarn.ShowBreakWarningHud);
        Assert.Equal(TimeSpan.FromMinutes(5), fiveMinWarn.BreakWarningCountdown);
        Assert.True(fiveMinWarn.Actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningFiveMinuteMilestone));
        Assert.False(fiveMinWarn.Actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningOneMinuteMilestone));

        // Next second at 04:59 -> HUD stays visible, milestone chime does NOT spam again
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        StateEvaluationSnapshot nextTick = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.True(nextTick.ShowBreakWarningHud);
        Assert.False(nextTick.Actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningFiveMinuteMilestone));

        // Advance to 01:00 remaining -> 01:00 toast + chime fallback fires once
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(59));
        StateEvaluationSnapshot oneMinWarn = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(TimeSpan.FromMinutes(1), oneMinWarn.BreakWarningCountdown);
        Assert.True(oneMinWarn.Actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningOneMinuteMilestone));

        // Advance final 01:00 (00:00 of break) -> HARD_CUT back into STUDY_LOCKED
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(1));
        StateEvaluationSnapshot hardCut = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.StudyLocked, hardCut.State);
        Assert.False(hardCut.ShowBreakWarningHud);
        Assert.True(hardCut.Actions.HasFlag(EnforcementActionFlags.ApplySessionNetworkBlocks));
        Assert.True(hardCut.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.True(hardCut.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // Advance remaining 90m Study + 20m Break + 20m Study (130m) -> Natural 00:00:00 Clean Recovery to IDLE!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(130));
        StateEvaluationSnapshot finished = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.Idle, finished.State);
        Assert.True(machine.CanModifyConfiguration);
        Assert.True(finished.Actions.HasFlag(EnforcementActionFlags.ClearSessionNetworkBlocks));
        Assert.True(finished.Actions.HasFlag(EnforcementActionFlags.ClearAllAppLaunchBlocks));
        Assert.True(finished.Actions.HasFlag(EnforcementActionFlags.CompleteAndClearCheckpoint));
    }

    [Fact]
    public void ValorantMatchGracePeriod_AllowsActiveMatch_BlocksOtherDistractions_KillsOnLobbyReturn_AndPreservesFullStudyTime()
    {
        (FakeMonotonicClock clock, EnforcementStateMachine machine) = CreateHarness();

        var plan = new SessionPlan(
            blocks:
            [
                new SessionBlock(0, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(20)),
                new SessionBlock(1, SessionBlockKind.Study, TimeSpan.FromMinutes(60))
            ],
            valorantGraceMaxDuration: TimeSpan.FromMinutes(45),
            valorantLobbyKillDelay: TimeSpan.FromSeconds(3));

        machine.StartSession(Guid.NewGuid(), plan);

        // Break expires at 20:00 while Valorant is actively InMatch!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(20));
        StateEvaluationSnapshot atBreakEnd = machine.EvaluateTick(ValorantActivityState.InMatch, isNonValorantBlockedAppRunning: false);

        Assert.Equal(EnforcementState.MatchGracePeriod, atBreakEnd.State);
        Assert.True(atBreakEnd.ShowValorantGraceBadge);
        // Other distractions are immediately blocked, while Valorant is NOT killed mid-match!
        Assert.True(atBreakEnd.Actions.HasFlag(EnforcementActionFlags.ApplySessionNetworkBlocks));
        Assert.True(atBreakEnd.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.False(atBreakEnd.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // 12 minutes into overtime match -> still in grace period, 33m grace cap remaining, and 60m Study block still preserved!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(12));
        StateEvaluationSnapshot midMatch = machine.EvaluateTick(ValorantActivityState.InMatch, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, midMatch.State);
        Assert.Equal(TimeSpan.FromMinutes(33), midMatch.ValorantGraceRemaining);
        Assert.Equal(TimeSpan.FromMinutes(60), midMatch.RemainingInCurrentBlock);

        // Match ends -> detector observes LobbyOrMenu! Wait 3 seconds (<= 5s rule) and kill Valorant + lock IFEO!
        StateEvaluationSnapshot lobbyDetected = machine.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, lobbyDetected.State);

        clock.AdvanceMonotonic(TimeSpan.FromSeconds(3));
        StateEvaluationSnapshot killedAfterLobby = machine.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.StudyLocked, killedAfterLobby.State);
        Assert.False(killedAfterLobby.ShowValorantGraceBadge);
        Assert.True(killedAfterLobby.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
        // Full 60 minutes of scheduled Study remains intact!
        Assert.Equal(TimeSpan.FromMinutes(60), killedAfterLobby.RemainingInCurrentBlock);
    }

    [Fact]
    public void ValorantInLobbyAtBreakEnd_IsKilledImmediatelyWithoutGracePeriod()
    {
        (FakeMonotonicClock clock, EnforcementStateMachine machine) = CreateHarness();

        var plan = new SessionPlan(
            blocks:
            [
                new SessionBlock(0, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(20)),
                new SessionBlock(1, SessionBlockKind.Study, TimeSpan.FromMinutes(60))
            ]);

        machine.StartSession(Guid.NewGuid(), plan);

        // Break expires while Valorant is merely sitting in Lobby/Menu -> Immediate Hard Cut!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(20));
        StateEvaluationSnapshot cutoff = machine.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);

        Assert.Equal(EnforcementState.StudyLocked, cutoff.State);
        Assert.False(cutoff.ShowValorantGraceBadge);
        Assert.True(cutoff.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
    }

    [Fact]
    public void ResumeFromEncryptedCheckpoint_AfterPcRebootMidSession_ResumesStudyLockedForRemainingDuration()
    {
        var clock = new FakeMonotonicClock { ElapsedMilliseconds = 800_000L };
        var sharedProtector = new InMemoryCheckpointKeyProtector();

        var timerBefore = new MonotonicSessionTimer(clock, sharedProtector);
        using var lockoutBefore = new RotatingLockoutEngine();
        var machineBefore = new EnforcementStateMachine(timerBefore, lockoutBefore);

        SessionPlan plan = SessionPlan.CreateCyclic(TimeSpan.FromMinutes(90), TimeSpan.FromMinutes(20), cycles: 1);
        Guid sessionId = Guid.NewGuid();
        machineBefore.StartSession(sessionId, plan);

        clock.AdvanceMonotonic(TimeSpan.FromMinutes(35));
        machineBefore.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: false);
        EncryptedSessionCheckpoint checkpoint = machineBefore.CreateCheckpoint();

        // Simulate hard PC reboot (Environment.TickCount64 resets back to 3_000 ms)
        clock.SimulateHardPcReboot(postBootTickMs: 3_000L);

        var timerAfter = new MonotonicSessionTimer(clock, sharedProtector);
        using var lockoutAfter = new RotatingLockoutEngine();
        var machineAfter = new EnforcementStateMachine(timerAfter, lockoutAfter);

        StateEvaluationSnapshot resumed = machineAfter.ResumeFromEncryptedCheckpoint(checkpoint);

        Assert.Equal(EnforcementState.StudyLocked, resumed.State);
        Assert.False(machineAfter.CanModifyConfiguration);
        Assert.Equal(TimeSpan.FromMinutes(55), resumed.RemainingInCurrentBlock);
        Assert.True(resumed.Actions.HasFlag(EnforcementActionFlags.ApplySessionNetworkBlocks));
        Assert.True(resumed.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.True(resumed.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
    }
}
