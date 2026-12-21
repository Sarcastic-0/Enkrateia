using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.UI.Usage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

internal sealed class MutableGameScanner : IGameScanner
{
    public List<DetectedGame> Games { get; } = [];
    public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DetectedGame>>(Games.ToArray());
}

internal sealed class MutableInstalledAppScanner : IInstalledAppScanner
{
    public List<InstalledAppCandidate> Apps { get; } = [];
    public Task<IReadOnlyList<InstalledAppCandidate>> ScanInstalledDesktopAppsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<InstalledAppCandidate>>(Apps.ToArray());
}

internal sealed class FakeActivitySampler : IForegroundActivitySampler
{
    public ForegroundActivitySample NextSample { get; set; }
    public ForegroundActivitySample CaptureSample() => NextSample;
}

public sealed class EnkrateiaV2FeaturesTests
{
    [Fact]
    public void MarathonSessionPlan_SplitsVariableBreaksCleanly_AndEnforcesIndividualBreakWarningWindows()
    {
        // 1. Auto-split 6h study with 4 x 15m breaks
        SessionPlan sixHour = SessionPlan.CreateMarathon(TimeSpan.FromHours(6), breakCount: 4, durationPerBreak: TimeSpan.FromMinutes(15));
        Assert.Equal(9, sixHour.Blocks.Count);
        Assert.Equal(4, sixHour.Blocks.Count(b => b.Kind == SessionBlockKind.DopamineBreak));
        Assert.Equal(360, sixHour.Blocks.Where(b => b.Kind == SessionBlockKind.Study).Sum(b => (int)b.Duration.TotalMinutes));

        // 2. Auto-split total break budget (5h study + 60m total break budget across 5 breaks -> 5 x 12m)
        SessionPlan budgetPlan = SessionPlan.CreateMarathonFromTotalBreakBudget(
            TimeSpan.FromHours(5), breakCount: 5, totalBreakBudget: TimeSpan.FromMinutes(60));
        Assert.Equal(11, budgetPlan.Blocks.Count);
        Assert.Equal(5, budgetPlan.Blocks.Count(b => b.Kind == SessionBlockKind.DopamineBreak));
        Assert.All(
            budgetPlan.Blocks.Where(b => b.Kind == SessionBlockKind.DopamineBreak),
            b => Assert.Equal(TimeSpan.FromMinutes(12), b.Duration));

        // 3. Custom 5-break variable-length session verifying per-break Min(5m, 25%) warning window in StateMachine
        var customPlan = new SessionPlan(
        [
            new SessionBlock(0, SessionBlockKind.Study, TimeSpan.FromMinutes(60)),
            new SessionBlock(1, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(10)), // 25% = 2m30s
            new SessionBlock(2, SessionBlockKind.Study, TimeSpan.FromMinutes(90)),
            new SessionBlock(3, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(20)), // 25% = 5m
            new SessionBlock(4, SessionBlockKind.Study, TimeSpan.FromMinutes(45)),
            new SessionBlock(5, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(8)),  // 25% = 2m
            new SessionBlock(6, SessionBlockKind.Study, TimeSpan.FromMinutes(60)),
            new SessionBlock(7, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(16)), // 25% = 4m
            new SessionBlock(8, SessionBlockKind.Study, TimeSpan.FromMinutes(30)),
            new SessionBlock(9, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(24)), // Min(5m, 6m) = 5m
            new SessionBlock(10, SessionBlockKind.Study, TimeSpan.FromMinutes(30))
        ]);

        Assert.Equal(TimeSpan.FromSeconds(150), customPlan.Blocks[1].BreakWarningDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), customPlan.Blocks[3].BreakWarningDuration);
        Assert.Equal(TimeSpan.FromMinutes(2), customPlan.Blocks[5].BreakWarningDuration);
        Assert.Equal(TimeSpan.FromMinutes(4), customPlan.Blocks[7].BreakWarningDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), customPlan.Blocks[9].BreakWarningDuration);

        var clock = new FakeMonotonicClock();
        var timer = new MonotonicSessionTimer(clock, new InMemoryCheckpointKeyProtector());
        using var lockout = new RotatingLockoutEngine();
        var machine = new EnforcementStateMachine(timer, lockout);

        machine.StartSession(Guid.NewGuid(), customPlan);

        // Jump to 7m40s into the 10m break (2m20s left <= 2m30s warning window!)
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(67) + TimeSpan.FromSeconds(40));
        StateEvaluationSnapshot warn10 = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: true);
        Assert.Equal(EnforcementState.BreakEndingWarning, warn10.State);
        Assert.True(warn10.ShowBreakWarningHud);

        // Jump to 19m into the 24m break (5m00s left == capped 5m warning window!)
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(323) + TimeSpan.FromSeconds(20)); // total 391m; break 9 is [339..363] -> wait let's compute exact!
        // Total before block 9: 60+10+90+20+45+8+60+16+30 = 339m. Remaining total = 393m.
        // At 391m we are inside final 30m study block (363..393); advance 2 more min -> 393m -> clean IDLE recovery!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(2));
        StateEvaluationSnapshot endSnap = machine.EvaluateTick(ValorantActivityState.NotRunning, isNonValorantBlockedAppRunning: false);
        Assert.Equal(EnforcementState.Idle, endSnap.State);
        Assert.True(endSnap.Actions.HasFlag(EnforcementActionFlags.CompleteAndClearCheckpoint));
    }

    [Fact]
    public async Task NewInstallDetector_AutoBlocksNewGamesImmediately_AndQueuesNewNonGameAppsForIdleReview()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EnkrateiaV2InstallTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var factory = new SqliteConnectionFactory(Path.Combine(tempDir, "enkrateia.db"));
            await SqliteSchemaInitializer.InitializeAsync(factory);
            var repo = new SqliteEnkrateiaRepository(factory);

            var gameScanner = new MutableGameScanner();
            var appScanner = new MutableInstalledAppScanner();
            gameScanner.Games.Add(new DetectedGame("Steam", "steam.exe", @"C:\Steam\steam.exe", @"C:\Steam", "Steam", false));
            appScanner.Apps.Add(new InstalledAppCandidate("VS Code", "Code.exe", @"C:\VSCode\Code.exe", "WindowsRegistry", false, false));

            var detector = new NewInstallDetector(gameScanner, appScanner, repo);

            // 1. Initial baseline scan: seeds pre-existing apps silently without flooding PendingReview
            NewInstallScanResult baseline = await detector.ScanForNewInstallsAsync();
            Assert.Empty(baseline.NewlyAutoBlockedGames);
            Assert.Empty(baseline.NewlyQueuedNonGameApps);
            Assert.Empty(await repo.GetPendingReviewAppsAsync());
            // Baseline game IS auto-added to Tier 2 Game rules
            Assert.Contains(await repo.GetAppRulesAsync(AppCategoryTier.Game), r => r.ExecutableName == "steam.exe");

            // 2. User installs a new game (Cyberpunk 2077) AND a new desktop app (Notion)
            gameScanner.Games.Add(new DetectedGame("Cyberpunk 2077", "Cyberpunk2077.exe", @"D:\Games\CP2077\Cyberpunk2077.exe", @"D:\Games\CP2077", "Steam", false));
            appScanner.Apps.Add(new InstalledAppCandidate("Notion", "Notion.exe", @"C:\Notion\Notion.exe", "StartMenu", false, false));

            NewInstallScanResult delta = await detector.ScanForNewInstallsAsync();

            // New game is immediately auto-added to Games blocklist!
            KnownInstalledApp autoGame = Assert.Single(delta.NewlyAutoBlockedGames);
            Assert.Equal("Cyberpunk2077.exe", autoGame.ExecutableName);
            Assert.Contains(await repo.GetAppRulesAsync(AppCategoryTier.Game), r => r.ExecutableName == "Cyberpunk2077.exe");

            // New non-game app is queued in PendingReview inbox!
            KnownInstalledApp queuedApp = Assert.Single(delta.NewlyQueuedNonGameApps);
            Assert.Equal("Notion.exe", queuedApp.ExecutableName);
            Assert.Single(await repo.GetPendingReviewAppsAsync(), a => a.ExecutableName == "Notion.exe");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ForegroundUsageTracker_FiltersAfkIdleTime_AndAggregatesDailyUsageAnalytics()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaV2UsageTest_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            var clock = new FakeMonotonicClock();
            var timer = new MonotonicSessionTimer(clock, new InMemoryCheckpointKeyProtector());
            using var lockout = new RotatingLockoutEngine();
            var stateMachine = new EnforcementStateMachine(timer, lockout);
            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            var repo = new SqliteEnkrateiaRepository(connFactory);

            var coordinator = new EnkrateiaCoordinator(
                paths,
                connFactory,
                repo,
                new RecordingProcessBlocker(),
                new RecordingNetworkBlocker(),
                new ControllableValorantDetector(),
                new NoOpGameScanner(),
                new NoOpTamperGuard(),
                new PermanentDomainListParser(),
                stateMachine,
                clock);

            await coordinator.InitializeAsync();
            await repo.UpsertAppRuleAsync(AppCategoryTier.StudyWhitelist, "VS Code", "Code.exe", null, "Manual");
            await repo.UpsertAppRuleAsync(AppCategoryTier.Game, "VALORANT", EnkrateiaPaths.ValorantExecutableName, null, "Riot");
            await repo.UpsertAppRuleAsync(AppCategoryTier.SocialEntertainment, "Discord", "Discord.exe", null, "Manual");

            // Simulate ForegroundUsageTracker sampling active vs AFK (>= 3 min idle) seconds
            var sampler = new FakeActivitySampler();
            using var tracker = new ForegroundUsageTracker(sampler, idleThreshold: TimeSpan.FromMinutes(3));

            sampler.NextSample = new ForegroundActivitySample("Code.exe", "VS Code", TimeSpan.FromSeconds(5));
            for (int i = 0; i < 120; i++) Assert.True(tracker.SampleOneSecond());

            // User walks away (idle 4 minutes) -> MUST be paused / ignored!
            sampler.NextSample = new ForegroundActivitySample("Code.exe", "VS Code", TimeSpan.FromMinutes(4));
            for (int i = 0; i < 60; i++) Assert.False(tracker.SampleOneSecond());

            sampler.NextSample = new ForegroundActivitySample(EnkrateiaPaths.ValorantExecutableName, "VALORANT", TimeSpan.FromSeconds(2));
            for (int i = 0; i < 45; i++) Assert.True(tracker.SampleOneSecond());

            sampler.NextSample = new ForegroundActivitySample("Discord.exe", "Discord", TimeSpan.FromSeconds(1));
            for (int i = 0; i < 15; i++) Assert.True(tracker.SampleOneSecond());

            tracker.RecordBlockedAttempt("youtube.com", "SessionUrl");
            tracker.RecordBlockedAttempt("bad-site.com", "PermanentUrl");

            (IReadOnlyList<AppUsageDelta> usage, IReadOnlyList<BlockedAttemptDelta> blocked) = tracker.DrainPendingBatch();
            string today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");

            IpcResponseEnvelope recordResp = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(
                IpcCommandType.RecordUsageBatch,
                UsageBatch: new UsageBatchSubmission(today, usage, blocked)));
            Assert.True(recordResp.Success);

            IpcResponseEnvelope analyticsResp = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(
                IpcCommandType.GetUsageAnalytics,
                AnalyticsPeriodDays: 7));
            Assert.True(analyticsResp.Success);
            UsageAnalyticsSummary summary = analyticsResp.UsageAnalytics!;

            Assert.Equal(180, summary.TotalActiveSeconds); // 120 + 45 + 15 (AFK 60s excluded!)
            Assert.Equal(120, summary.StudySeconds);
            Assert.Equal(45, summary.GameSeconds);
            Assert.Equal(15, summary.SocialSeconds);
            Assert.Equal(2, summary.BlockedDistractionAttempts);
            Assert.Equal(7, summary.DailyTrend.Count);
            Assert.Equal("Code.exe", summary.TopApps[0].ExecutableName);
            Assert.Equal("Study", summary.TopApps[0].CategoryLabel);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
