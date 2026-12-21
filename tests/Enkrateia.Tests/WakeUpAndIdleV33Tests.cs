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

public sealed class WakeUpAndIdleV33Tests
{
    [Fact]
    public void DormancyStateTracker_IndividualTriggerToggles_ControlStartupSleepAndInactivityIndependently()
    {
        var tracker = new DormancyStateTracker();
        DateTimeOffset now = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);

        // Disable Startup & Sleep, keep Inactivity enabled at 3.5h (210m)
        tracker.ApplySettings(new WakeUpGateSettings(
            InactivityThresholdMinutes: 210,
            TriggerOnStartup: false,
            TriggerOnSleepResume: false,
            TriggerOnInactivity: true,
            PauseIdleDuringMediaPlayback: true));

        Assert.False(tracker.EvaluateStartupTrigger(EnforcementState.Idle));
        tracker.OnSystemSuspendOrLock(now);
        Assert.False(tracker.OnSystemResumeOrUnlock(EnforcementState.Idle, now.AddHours(5)));

        // Screen inactivity at 210m still transitions to Dormant -> triggers on first input
        DormancyTickResult dormant = tracker.EvaluateSample(TimeSpan.FromMinutes(210), EnforcementState.Idle, now.AddHours(4));
        Assert.Equal(DormancyPhase.Dormant, dormant.Phase);
        DormancyTickResult wake = tracker.EvaluateSample(TimeSpan.FromSeconds(1), EnforcementState.Idle, now.AddHours(4).AddSeconds(5));
        Assert.True(wake.ShouldShowWakeUpGate);
        tracker.ConfirmSessionModeSelected();

        // Disable Inactivity only -> 5h idle never triggers Dormant
        tracker.ApplySettings(new WakeUpGateSettings(
            InactivityThresholdMinutes: 60,
            TriggerOnStartup: true,
            TriggerOnSleepResume: true,
            TriggerOnInactivity: false,
            PauseIdleDuringMediaPlayback: true));

        DormancyTickResult noIdle = tracker.EvaluateSample(TimeSpan.FromHours(5), EnforcementState.Idle, now.AddHours(10));
        Assert.Equal(DormancyPhase.Active, noIdle.Phase);
        Assert.False(noIdle.ShouldShowWakeUpGate);
        Assert.True(tracker.EvaluateStartupTrigger(EnforcementState.Idle));
    }

    [Fact]
    public void DormancyStateTracker_SmartMediaGuard_SuppressesIdleTransitionWhileLectureIsPlaying()
    {
        var tracker = new DormancyStateTracker();
        DateTimeOffset now = new(2026, 12, 21, 16, 0, 0, TimeSpan.Zero);

        tracker.ApplySettings(new WakeUpGateSettings(
            InactivityThresholdMinutes: 60,
            TriggerOnStartup: true,
            TriggerOnSleepResume: true,
            TriggerOnInactivity: true,
            PauseIdleDuringMediaPlayback: true));

        // Watching a 90-minute lecture without touching mouse/keyboard -> media playing suppresses Dormant!
        DormancyTickResult duringLecture = tracker.EvaluateSample(
            TimeSpan.FromMinutes(90),
            EnforcementState.Idle,
            now,
            isMediaPlaying: true);
        Assert.Equal(DormancyPhase.Active, duringLecture.Phase);
        Assert.False(duringLecture.ShouldShowWakeUpGate);

        // Once media stops playing and user is still idle past 60m -> transitions to Dormant normally
        DormancyTickResult afterLecture = tracker.EvaluateSample(
            TimeSpan.FromMinutes(91),
            EnforcementState.Idle,
            now.AddMinutes(1),
            isMediaPlaying: false);
        Assert.Equal(DormancyPhase.Dormant, afterLecture.Phase);
    }

    [Theory]
    [InlineData(60)]  // 1h preset
    [InlineData(210)] // 3.5h preset
    [InlineData(300)] // 5h preset
    [InlineData(420)] // 7h custom
    public async Task Coordinator_PersistsWakeUpGateSettingsInSqliteAcrossRestart(int thresholdMinutes)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaV33WakeUp_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            var clock = new FakeMonotonicClock { UtcNow = new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero) };
            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            await SqliteSchemaInitializer.InitializeAsync(connFactory);
            var repo = new SqliteEnkrateiaRepository(connFactory);

            EnkrateiaCoordinator MakeCoordinator() => new(
                paths,
                connFactory,
                repo,
                new RecordingProcessBlocker(),
                new RecordingNetworkBlocker(),
                new NoopValorant(),
                new NoopScanner(),
                new NoopTamper(),
                new PermanentDomainListParser(),
                new EnforcementStateMachine(new MonotonicSessionTimer(clock, new InMemKey()), new RotatingLockoutEngine()),
                clock);

            var c1 = MakeCoordinator();
            await c1.InitializeAsync();

            var desired = new WakeUpGateSettings(
                InactivityThresholdMinutes: thresholdMinutes,
                TriggerOnStartup: true,
                TriggerOnSleepResume: false,
                TriggerOnInactivity: true,
                PauseIdleDuringMediaPlayback: true);

            IpcResponseEnvelope saveResp = await c1.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.SetWakeUpGateSettings, WakeUpGateSettings: desired));
            Assert.True(saveResp.Success);
            Assert.Equal(desired, saveResp.Status?.WakeUpGateSettings);

            // Simulate daemon/service restart -> verify settings reload identically from SQLite!
            var c2 = MakeCoordinator();
            await c2.InitializeAsync();
            IpcResponseEnvelope reloaded = await c2.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.True(reloaded.Success);
            Assert.Equal(desired, reloaded.Status?.WakeUpGateSettings);
            Assert.Equal(thresholdMinutes, reloaded.Status?.WakeUpDormancyMinutes);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class InMemKey : ICheckpointKeyProtector
    {
        private readonly byte[] _k = new byte[32];
        public byte[] GetOrCreateCheckpointKey() => _k;
    }

    private sealed class NoopValorant : IValorantStateDetector
    {
        public event EventHandler<ValorantActivityState>? StateChanged { add { } remove { } }
        public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken ct = default) => Task.FromResult(ValorantActivityState.NotRunning);
    }

    private sealed class NoopScanner : IGameScanner
    {
        public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DetectedGame>>([]);
    }

    private sealed class NoopTamper : ITamperGuard
    {
        public Task EnforceDataDirectoryAclsAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task HardenServiceProtectionAsync(string serviceName, CancellationToken ct = default) => Task.CompletedTask;
    }
}
