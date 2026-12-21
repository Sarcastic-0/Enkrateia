using System.Text.Json;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

public sealed class SessionModesAndWorkTierTests
{
    [Fact]
    public void TimedGamingMode_WarnsInFinalFiveMinutes_ThenHardCutsGamesAndReturnsToIdle()
    {
        var clock = new FakeMonotonicClock();
        var timer = new MonotonicSessionTimer(clock, new InMemoryKeyProtector());
        var lockout = new RotatingLockoutEngine();
        var sm = new EnforcementStateMachine(timer, lockout);

        SessionPlan plan = SessionPlan.CreateTimedGaming(TimeSpan.FromMinutes(60));
        Assert.Equal(SessionMode.Gaming, plan.Mode);

        StateEvaluationSnapshot started = sm.StartSession(Guid.NewGuid(), plan);
        Assert.Equal(EnforcementState.DopamineBreak, started.State);
        Assert.True(started.Lockout.IsLocked);

        // 56 minutes elapsed (4m remaining <= 5m warning window) -> BreakEndingWarning + HUD
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(56));
        StateEvaluationSnapshot warn = sm.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.BreakEndingWarning, warn.State);
        Assert.True(warn.ShowBreakWarningHud);
        Assert.True(warn.Actions.HasFlag(EnforcementActionFlags.NotifyBreakWarningFiveMinuteMilestone));

        // 60m01s elapsed -> Hard Cut games and return cleanly to IDLE
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(1));
        StateEvaluationSnapshot ended = sm.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.Idle, ended.State);
        Assert.False(ended.Lockout.IsLocked);
        Assert.True(ended.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.True(ended.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
        Assert.True(ended.Actions.HasFlag(EnforcementActionFlags.ClearAllAppLaunchBlocks));
        Assert.True(ended.Actions.HasFlag(EnforcementActionFlags.CompleteAndClearCheckpoint));
    }

    [Fact]
    public void TimedGamingMode_GrantsValorantMatchGraceAtZero_ThenKillsOnLobbyReturn()
    {
        var clock = new FakeMonotonicClock();
        var timer = new MonotonicSessionTimer(clock, new InMemoryKeyProtector());
        var lockout = new RotatingLockoutEngine();
        var sm = new EnforcementStateMachine(timer, lockout);

        SessionPlan plan = SessionPlan.CreateTimedGaming(TimeSpan.FromMinutes(30));
        sm.StartSession(Guid.NewGuid(), plan, ValorantActivityState.InMatch);

        // Time expires while Valorant is InMatch -> enters MatchGracePeriod (kills other games immediately, spares Valorant)
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        StateEvaluationSnapshot grace = sm.EvaluateTick(ValorantActivityState.InMatch, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, grace.State);
        Assert.True(grace.ShowValorantGraceBadge);
        Assert.True(grace.Actions.HasFlag(EnforcementActionFlags.BlockAndKillStandardAppsAndGames));
        Assert.False(grace.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));

        // Match ends -> returns to Lobby -> after lobby kill delay (3s), kills Valorant and returns cleanly to IDLE
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(5));
        StateEvaluationSnapshot lobby0 = sm.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.MatchGracePeriod, lobby0.State);

        clock.AdvanceMonotonic(TimeSpan.FromSeconds(4));
        StateEvaluationSnapshot done = sm.EvaluateTick(ValorantActivityState.LobbyOrMenu, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.Idle, done.State);
        Assert.True(done.Actions.HasFlag(EnforcementActionFlags.BlockAndKillValorant));
        Assert.True(done.Actions.HasFlag(EnforcementActionFlags.CompleteAndClearCheckpoint));
    }

    [Fact]
    public async Task WorkMode_AndWorkCategoryTier_TrackWorkTimeSeparatelyFromStudyTime()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaWorkModeTest_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            var clock = new FakeMonotonicClock { UtcNow = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero) };
            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            await SqliteSchemaInitializer.InitializeAsync(connFactory);
            var repo = new SqliteEnkrateiaRepository(connFactory);

            var coordinator = new EnkrateiaCoordinator(
                paths,
                connFactory,
                repo,
                new RecordingProcessBlocker(),
                new RecordingNetworkBlocker(),
                new DummyValorantDetector(),
                new DummyGameScanner(),
                new DummyTamperGuard(),
                new PermanentDomainListParser(),
                new EnforcementStateMachine(new MonotonicSessionTimer(clock, new InMemoryKeyProtector()), new RotatingLockoutEngine()),
                clock);

            await coordinator.InitializeAsync();

            // Classify one Study app and one Work app
            await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(
                IpcCommandType.UpsertAppRule,
                AppRuleToUpsert: new UpsertAppRuleRequest(AppCategoryTier.StudyWhitelist, "Anki", "anki.exe", null)));
            await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(
                IpcCommandType.UpsertAppRule,
                AppRuleToUpsert: new UpsertAppRuleRequest(AppCategoryTier.WorkWhitelist, "VS Code", "Code.exe", null)));

            // Record foreground usage for both apps on today's local date
            string today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
            await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(
                IpcCommandType.RecordUsageBatch,
                UsageBatch: new UsageBatchSubmission(today,
                [
                    new AppUsageDelta("anki.exe", "Anki", 1800),
                    new AppUsageDelta("Code.exe", "VS Code", 3600)
                ])));

            // Verify analytics separates WorkSeconds (3600) cleanly from StudySeconds (1800)
            IpcResponseEnvelope analyticsResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.GetUsageAnalytics, AnalyticsPeriodDays: 1));
            Assert.True(analyticsResp.Success);
            Assert.NotNull(analyticsResp.UsageAnalytics);
            Assert.Equal(1800, analyticsResp.UsageAnalytics!.StudySeconds);
            Assert.Equal(3600, analyticsResp.UsageAnalytics.WorkSeconds);
            Assert.Equal(5400, analyticsResp.UsageAnalytics.TotalActiveSeconds);
            Assert.Contains(analyticsResp.UsageAnalytics.TopApps, a => a.ExecutableName == "Code.exe" && a.CategoryLabel == "Work");
            Assert.Contains(analyticsResp.UsageAnalytics.TopApps, a => a.ExecutableName == "anki.exe" && a.CategoryLabel == "Study");

            // Start a Work Mode session and verify ActiveSessionMode == SessionMode.Work + JSON roundtrip
            SessionPlan workPlan = SessionPlan.CreateMarathon(TimeSpan.FromHours(2), breakCount: 1, durationPerBreak: TimeSpan.FromMinutes(15), mode: SessionMode.Work);
            string json = JsonSerializer.Serialize(workPlan);
            SessionPlan? roundTripped = JsonSerializer.Deserialize<SessionPlan>(json);
            Assert.NotNull(roundTripped);
            Assert.Equal(SessionMode.Work, roundTripped!.Mode);

            IpcResponseEnvelope startResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.StartSession, SessionPlan: workPlan));
            Assert.True(startResp.Success);
            Assert.Equal(SessionMode.Work, startResp.Status?.ActiveSessionMode);
            Assert.Equal(EnforcementState.StudyLocked, startResp.Status?.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class InMemoryKeyProtector : ICheckpointKeyProtector
    {
        private readonly byte[] _key = new byte[32];
        public byte[] GetOrCreateCheckpointKey() => _key;
    }

    private sealed class DummyValorantDetector : IValorantStateDetector
    {
        public event EventHandler<ValorantActivityState>? StateChanged { add { } remove { } }
        public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ValorantActivityState.NotRunning);
    }

    private sealed class DummyGameScanner : IGameScanner
    {
        public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DetectedGame>>([]);
    }

    private sealed class DummyTamperGuard : ITamperGuard
    {
        public Task EnforceDataDirectoryAclsAsync(string dataDirectoryPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
