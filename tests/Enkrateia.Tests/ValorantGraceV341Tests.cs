using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Enkrateia.Platform.Windows.Games;
using Xunit;

namespace Enkrateia.Tests;

public sealed class ValorantGraceV341Tests
{
    [Fact]
    public async Task RealRiotShooterGameLog_DetectsLobby_AgentSelect_InMatch_AndReturnToLobby()
    {
        string tempLog = Path.Combine(Path.GetTempPath(), $"val-real-{Guid.NewGuid():N}.log");
        try
        {
            // 1. Startup -> MainMenu (Lobby)
            File.WriteAllText(tempLog, string.Join(Environment.NewLine,
            [
                "[2026.12.24-20.00.01:100][  0]LogMapLoadModel: Update: [Map Name: Init | Changed: TRUE]",
                "[2026.12.24-20.00.10:200][100]LogPlatformSessionManager: Loopstate changed from INVALID to MENUS",
                "[2026.12.24-20.00.15:300][200]LogMapLoadModel: Update: [Map Name: MainMenuV2 | Changed: TRUE]",
                "[2026.12.24-20.00.18:400][220]LogGameFlowStateManager: [PlatformTime: 100.0] Broadcasting state changed to MainMenu"
            ]) + Environment.NewLine);

            var detector = new PassiveValorantStateDetector(
                explicitLogFilePath: tempLog,
                valorantPidProvider: () => [4242],
                udpSocketCountOverride: _ => 0);

            Assert.Equal(ValorantActivityState.LobbyOrMenu, await detector.GetCurrentStateAsync());

            // 2. Entering Agent Select (Pregame) -> MUST count as InMatch (grace protected!)
            File.AppendAllText(tempLog, string.Join(Environment.NewLine,
            [
                "[2026.12.24-20.01.00:100][300]LogPlatformSessionManager: Loopstate changed from MENUS to PREGAME",
                "[2026.12.24-20.01.02:200][310]LogGameFlowStateManager: [PlatformTime: 160.0] Transitioning from MainMenu to TransitionToPregame",
                "[2026.12.24-20.01.03:300][315]LogMapLoadModel: Update: [Map Name: CharacterSelectPersistentLevel | Changed: TRUE]",
                "[2026.12.24-20.01.03:400][316]LogGameFlowStateManager: [PlatformTime: 161.0] Broadcasting state changed to Pregame"
            ]) + Environment.NewLine);

            Assert.Equal(ValorantActivityState.InMatch, await detector.GetCurrentStateAsync());

            // 3. Loading into Active Match (InGame)
            File.AppendAllText(tempLog, string.Join(Environment.NewLine,
            [
                "[2026.12.24-20.02.00:100][400]LogPlatformSessionManager: Loopstate changed from PREGAME to INGAME",
                "[2026.12.24-20.02.01:200][410]LogGameFlowStateManager: [PlatformTime: 220.0] Transitioning from Pregame to TransitionToInGame",
                "[2026.12.24-20.02.10:300][450]LogMapLoadModel: Update: [Map Name: Ascent | Changed: TRUE]",
                "[2026.12.24-20.02.15:400][460]LogGameFlowStateManager: [PlatformTime: 235.0] Broadcasting state changed to InGame"
            ]) + Environment.NewLine);

            Assert.Equal(ValorantActivityState.InMatch, await detector.GetCurrentStateAsync());

            // 4. Match Ended -> Return to MainMenu / Lobby
            File.AppendAllText(tempLog, string.Join(Environment.NewLine,
            [
                "[2026.12.24-20.32.00:100][900]LogGameFlowStateManager: [PlatformTime: 2020.0] Transitioning from InGame to TransitionToMainMenu",
                "[2026.12.24-20.32.02:200][910]LogMapLoadModel: Update: [Map Name: MainMenuV2 | Changed: TRUE]",
                "[2026.12.24-20.32.04:300][920]LogGameFlowStateManager: [PlatformTime: 2024.0] Broadcasting state changed to MainMenu",
                "[2026.12.24-20.32.06:400][930]LogPlatformSessionManager: Loopstate changed from INGAME to MENUS"
            ]) + Environment.NewLine);

            Assert.Equal(ValorantActivityState.LobbyOrMenu, await detector.GetCurrentStateAsync());
        }
        finally
        {
            try { File.Delete(tempLog); } catch { }
        }
    }

    [Fact]
    public void LocalSystemMultiUserPathResolution_PicksNewestRealUserLog_SkipsPublicAndDefault()
    {
        string fakeUsersRoot = Path.Combine(Path.GetTempPath(), $"fake-users-{Guid.NewGuid():N}");
        try
        {
            string olderLog = Path.Combine(fakeUsersRoot, "PlayerOld", "AppData", "Local", "VALORANT", "Saved", "Logs", "ShooterGame.log");
            string newerLog = Path.Combine(fakeUsersRoot, "PlayerActive", "AppData", "Local", "VALORANT", "Saved", "Logs", "ShooterGame.log");
            string publicLog = Path.Combine(fakeUsersRoot, "Public", "AppData", "Local", "VALORANT", "Saved", "Logs", "ShooterGame.log");

            Directory.CreateDirectory(Path.GetDirectoryName(olderLog)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newerLog)!);
            Directory.CreateDirectory(Path.GetDirectoryName(publicLog)!);

            File.WriteAllText(olderLog, "old");
            File.SetLastWriteTimeUtc(olderLog, DateTime.UtcNow.AddHours(-3));

            File.WriteAllText(newerLog, "new");
            File.SetLastWriteTimeUtc(newerLog, DateTime.UtcNow.AddMinutes(-1));

            File.WriteAllText(publicLog, "public-ignored");
            File.SetLastWriteTimeUtc(publicLog, DateTime.UtcNow);

            var detector = new PassiveValorantStateDetector(
                valorantPidProvider: () => [999],
                usersRootOverride: fakeUsersRoot);

            Assert.Equal(newerLog, detector.ResolveShooterGameLogPath());
        }
        finally
        {
            try { Directory.Delete(fakeUsersRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MatchGracePeriod_RequiresTwoConsecutiveLobbyConfirmationsAtLeast5SecondsApart_AndIgnoresTransientUnknown()
    {
        var clock = new FakeMonotonicClock();
        var timer = new MonotonicSessionTimer(clock, new EphemeralKeyProtector());
        var lockout = new RotatingLockoutEngine();
        var sm = new EnforcementStateMachine(timer, lockout);

        // Timed Gaming session: 20 minutes
        var plan = new SessionPlan(
            [new SessionBlock(0, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(20))],
            valorantGraceMaxDuration: TimeSpan.FromMinutes(45),
            valorantLobbyKillDelay: TimeSpan.FromSeconds(5),
            mode: SessionMode.Gaming);

        sm.StartSession(Guid.NewGuid(), plan, ValorantActivityState.InMatch);

        // Timed Gaming reaches 00:00 while Valorant is InMatch -> enters MatchGracePeriod (NEVER kills Valorant!)
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(20));
        StateEvaluationSnapshot enterGrace = sm.EvaluateTick(ValorantActivityState.InMatch, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, enterGrace.State);
        Assert.False(enterGrace.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // Single Lobby confirmation at t+1s -> MUST NOT kill yet!
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        StateEvaluationSnapshot lobby1 = sm.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, lobby1.State);
        Assert.False(lobby1.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // Transient Unknown (e.g. file-read glitch) resets lobby debounce -> still in grace!
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(4));
        StateEvaluationSnapshot transient = sm.EvaluateTick(ValorantActivityState.Unknown, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, transient.State);

        // First real Lobby confirmation after match ends (t+10s) -> starts 5s debounce
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(5));
        StateEvaluationSnapshot realLobby1 = sm.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, realLobby1.State);

        // Second confirmation 5s later -> NOW terminates Valorant cleanly!
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(5));
        StateEvaluationSnapshot realLobby2 = sm.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.Idle, realLobby2.State);
        Assert.True(realLobby2.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
    }

    private sealed class EphemeralKeyProtector : ICheckpointKeyProtector
    {
        private readonly byte[] _key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        public byte[] GetOrCreateCheckpointKey() => _key;
    }

    [Fact]
    public void RiotClientRuntime_IsProtectedAlongsideValorantDuringMatchGrace()
    {
        Assert.True(BlockedAppRule.IsValorantOrRiotRuntimeExecutable("VALORANT-Win64-Shipping.exe"));
        Assert.True(BlockedAppRule.IsValorantOrRiotRuntimeExecutable("VALORANT.exe"));
        Assert.True(BlockedAppRule.IsValorantOrRiotRuntimeExecutable("RiotClientServices.exe"));
        Assert.False(BlockedAppRule.IsValorantOrRiotRuntimeExecutable("steam.exe"));
        Assert.False(BlockedAppRule.IsValorantOrRiotRuntimeExecutable("Discord.exe"));
    }

    [Fact]
    public async Task LegacySchemaVersion1PatternFile_AutoUpgradesWithV2RiotPatterns()
    {
        string tempCfg = Path.Combine(Path.GetTempPath(), $"val-v1-{Guid.NewGuid():N}.json");
        string tempLog = Path.Combine(Path.GetTempPath(), $"val-v1-log-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(tempCfg, """{"schemaVersion":1,"inMatchPatterns":["Gameplay started"],"lobbyOrMenuPatterns":["OnMatchEnded"]}""");
            File.WriteAllText(tempLog, "[2026.12.24-20.02.00:100][400]LogPlatformSessionManager: Loopstate changed from MENUS to INGAME\n");

            var detector = new PassiveValorantStateDetector(
                patternConfigJsonPath: tempCfg,
                explicitLogFilePath: tempLog,
                valorantPidProvider: () => [555],
                udpSocketCountOverride: _ => 0);

            Assert.Equal(ValorantActivityState.InMatch, await detector.GetCurrentStateAsync());
        }
        finally
        {
            try { File.Delete(tempCfg); } catch { }
            try { File.Delete(tempLog); } catch { }
        }
    }
}
