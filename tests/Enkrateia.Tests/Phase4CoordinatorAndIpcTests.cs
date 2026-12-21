using System.Text;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.UI.Audio;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

internal sealed class RecordingProcessBlocker : IProcessBlocker
{
    public HashSet<string> ActiveLaunchBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string[] Targets, bool ExcludeValorant)> TerminationCalls { get; } = [];
    public bool NonValorantGameRunning { get; set; }

    public Task ApplyLaunchBlocksAsync(IReadOnlyCollection<string> executableNames, CancellationToken cancellationToken = default)
    {
        foreach (string exe in executableNames)
        {
            ActiveLaunchBlocks.Add(exe);
        }
        return Task.CompletedTask;
    }

    public Task ClearAllLaunchBlocksAsync(CancellationToken cancellationToken = default)
    {
        ActiveLaunchBlocks.Clear();
        return Task.CompletedTask;
    }

    public Task<int> TerminateBlockedProcessesAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = false,
        CancellationToken cancellationToken = default)
    {
        TerminationCalls.Add((executableNames.ToArray(), excludeValorant));
        return Task.FromResult(executableNames.Count);
    }

    public Task<bool> IsAnyBlockedAppRunningAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(NonValorantGameRunning);

    public Task UpdateActiveWatchdogTargetsAsync(
        IReadOnlyCollection<string> blockedExecutableNames,
        IReadOnlyCollection<string> blockedFolderPaths,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class RecordingNetworkBlocker : INetworkBlocker
{
    public bool IsLocalDnsSinkholeActive => true;
    public HashSet<string> PermanentDomains { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SessionDomains { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HardeningEnabled { get; private set; }
    public int IntegrityChecks { get; private set; }

    public Task ApplyPermanentDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default)
    {
        PermanentDomains.Clear();
        foreach (string d in normalizedDomains) PermanentDomains.Add(d);
        return Task.CompletedTask;
    }

    public Task ApplySessionDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default)
    {
        SessionDomains.Clear();
        foreach (string d in normalizedDomains) SessionDomains.Add(d);
        return Task.CompletedTask;
    }

    public Task ClearSessionDomainsAsync(CancellationToken cancellationToken = default)
    {
        SessionDomains.Clear();
        return Task.CompletedTask;
    }

    public Task<bool> VerifyAndRestoreIntegrityAsync(CancellationToken cancellationToken = default)
    {
        IntegrityChecks++;
        return Task.FromResult(true);
    }

    public Task SetSessionNetworkHardeningAsync(bool enabled, IReadOnlyCollection<string> blockedExecutablePaths, CancellationToken cancellationToken = default)
    {
        HardeningEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task FlushDnsCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class ControllableValorantDetector : IValorantStateDetector
{
    public ValorantActivityState Current { get; set; } = ValorantActivityState.NotRunning;
    public event EventHandler<ValorantActivityState>? StateChanged;

    public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Current);

    public void SetState(ValorantActivityState next)
    {
        Current = next;
        StateChanged?.Invoke(this, next);
    }
}

internal sealed class NoOpGameScanner : IGameScanner
{
    public Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DetectedGame>>(
        [
            new DetectedGame("VALORANT", EnkrateiaPaths.ValorantExecutableName, null, null, "Riot Games", IsValorant: true)
        ]);
}

internal sealed class NoOpTamperGuard : ITamperGuard
{
    public Task EnforceDataDirectoryAclsAsync(string rootDataDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class Phase4CoordinatorAndIpcTests
{
    [Fact]
    public async Task Coordinator_Enforces24x7PermanentList_RejectsMutationsWhenLocked_EmitsHudAndChimeAlerts_AndRecoversCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "EnkrateiaCoordTest_" + Guid.NewGuid().ToString("N"));
        var paths = new EnkrateiaPaths(tempRoot);
        paths.EnsureDirectoriesExist();

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(paths.PermanentBlocklistsDirectory, "permanent.txt"),
                "0.0.0.0 always-blocked-247.com\n");

            var clock = new FakeMonotonicClock();
            var keyProtector = new InMemoryCheckpointKeyProtector();
            var timer = new MonotonicSessionTimer(clock, keyProtector);
            using var lockout = new RotatingLockoutEngine();
            var stateMachine = new EnforcementStateMachine(timer, lockout);

            var connFactory = new SqliteConnectionFactory(paths.DatabaseFilePath);
            var repo = new SqliteEnkrateiaRepository(connFactory);
            var processBlocker = new RecordingProcessBlocker();
            var networkBlocker = new RecordingNetworkBlocker();
            var valorantDetector = new ControllableValorantDetector();

            var coordinator = new EnkrateiaCoordinator(
                paths,
                connFactory,
                repo,
                processBlocker,
                networkBlocker,
                valorantDetector,
                new NoOpGameScanner(),
                new NoOpTamperGuard(),
                new PermanentDomainListParser(),
                stateMachine,
                clock);

            await coordinator.InitializeAsync();

            // 1. Permanent 24/7 domains active immediately in IDLE
            Assert.Contains("always-blocked-247.com", networkBlocker.PermanentDomains);
            Assert.Contains("www.always-blocked-247.com", networkBlocker.PermanentDomains);

            // 2. Roundtrip IPC frame serialization + CompleteOnboarding
            using var frameStream = new MemoryStream();
            var onboardingReq = new IpcRequestEnvelope(
                IpcCommandType.CompleteOnboarding,
                Onboarding: new OnboardingSubmission(
                    AppRules:
                    [
                        new UpsertAppRuleRequest(AppCategoryTier.Game, "Elden Ring", "eldenring.exe", null),
                        new UpsertAppRuleRequest(AppCategoryTier.Game, "VALORANT", EnkrateiaPaths.ValorantExecutableName, null)
                    ],
                    DomainRules:
                    [
                        new UpsertDomainRuleRequest(AppCategoryTier.SocialEntertainment, "youtube.com")
                    ]));

            await PipeFrameCodec.WriteFrameAsync(frameStream, onboardingReq, CancellationToken.None);
            frameStream.Position = 0;
            IpcRequestEnvelope? decodedOnboarding = await PipeFrameCodec.ReadFrameAsync<IpcRequestEnvelope>(frameStream, CancellationToken.None);
            Assert.NotNull(decodedOnboarding);

            IpcResponseEnvelope onboardingResp = await coordinator.HandleIpcRequestAsync(decodedOnboarding!);
            Assert.True(onboardingResp.Success);
            Assert.True(onboardingResp.Status!.IsOnboardingCompleted);

            // 3. Start Session: 30m Study -> 20m Dopamine Break -> 30m Study
            SessionPlan plan = SessionPlan.CreateCyclic(
                studyDuration: TimeSpan.FromMinutes(30),
                breakDuration: TimeSpan.FromMinutes(20),
                cycles: 2);
            // Adjust to 1 break: 30m Study -> 20m Break -> 30m Study
            plan = new SessionPlan(
            [
                new SessionBlock(0, SessionBlockKind.Study, TimeSpan.FromMinutes(30)),
                new SessionBlock(1, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(20)),
                new SessionBlock(2, SessionBlockKind.Study, TimeSpan.FromMinutes(30))
            ]);

            IpcResponseEnvelope startResp = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.StartSession, SessionPlan: plan));
            Assert.True(startResp.Success);
            Assert.Equal(EnforcementState.StudyLocked, startResp.Status!.State);
            Assert.Contains("youtube.com", networkBlocker.SessionDomains);
            Assert.Contains("eldenring.exe", processBlocker.ActiveLaunchBlocks);
            Assert.Contains(EnkrateiaPaths.ValorantExecutableName, processBlocker.ActiveLaunchBlocks);

            // 4. Attempting to delete rules or reload permanent blocklists while locked MUST fail!
            IpcResponseEnvelope forbiddenEdit = await coordinator.HandleIpcRequestAsync(
                new IpcRequestEnvelope(IpcCommandType.ReloadPermanentBlocklist));
            Assert.False(forbiddenEdit.Success);

            // 5. Enter 20m Dopamine Break at 30:00 -> session blocks lift, PERMANENT 24/7 blocklist stays untouched!
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(30));
            await coordinator.StepTickAsync();
            Assert.Empty(networkBlocker.SessionDomains);
            Assert.Empty(processBlocker.ActiveLaunchBlocks);
            Assert.Contains("always-blocked-247.com", networkBlocker.PermanentDomains);

            // 6. User plays Elden Ring into the 05:00 warning window (45:00 elapsed) -> Floating HUD + 05:00 Chime/Toast alert!
            processBlocker.NonValorantGameRunning = true;
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(15));
            await coordinator.StepTickAsync();

            IpcResponseEnvelope warn5Status = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.Equal(EnforcementState.BreakEndingWarning, warn5Status.Status!.State);
            Assert.True(warn5Status.Status.ShowBreakEndingWarningHud);
            Assert.Equal(UserAlertKind.BreakWarningFiveMinutes, warn5Status.Status.LastAlertKind);

            // 7. Final 01:00 warning milestone (49:00 elapsed) -> 01:00 Chime/Toast alert!
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(4));
            await coordinator.StepTickAsync();
            IpcResponseEnvelope warn1Status = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.Equal(UserAlertKind.BreakWarningOneMinute, warn1Status.Status!.LastAlertKind);

            // 8. Break ends at 50:00 while Valorant is actively InMatch!
            processBlocker.NonValorantGameRunning = false;
            valorantDetector.SetState(ValorantActivityState.InMatch);
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(1));
            await coordinator.StepTickAsync();

            IpcResponseEnvelope graceStatus = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.Equal(EnforcementState.MatchGracePeriod, graceStatus.Status!.State);
            Assert.True(graceStatus.Status.ShowValorantGraceBadge);
            // Elden Ring & YouTube are immediately re-blocked, while Valorant IFEO is withheld until match finishes!
            Assert.Contains("youtube.com", networkBlocker.SessionDomains);
            Assert.Contains("eldenring.exe", processBlocker.ActiveLaunchBlocks);
            Assert.DoesNotContain(EnkrateiaPaths.ValorantExecutableName, processBlocker.ActiveLaunchBlocks);

            // 9. Match ends -> Valorant transitions to LobbyOrMenu -> 3s later Valorant is killed & IFEO locked!
            valorantDetector.SetState(ValorantActivityState.LobbyOrMenu);
            await coordinator.StepTickAsync();
            clock.AdvanceMonotonic(TimeSpan.FromSeconds(3));
            await coordinator.StepTickAsync();

            Assert.Contains(EnkrateiaPaths.ValorantExecutableName, processBlocker.ActiveLaunchBlocks);

            // 10. Advance final 30m Study -> guaranteed Clean Recovery at 00:00:00!
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(30));
            await coordinator.StepTickAsync();

            IpcResponseEnvelope finalStatus = await coordinator.HandleIpcRequestAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus));
            Assert.Equal(EnforcementState.Idle, finalStatus.Status!.State);
            Assert.Empty(networkBlocker.SessionDomains);
            Assert.Empty(processBlocker.ActiveLaunchBlocks);
            Assert.Contains("always-blocked-247.com", networkBlocker.PermanentDomains);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ChimeAudioPlayer_SynthesizesValidRiffWavePcmBuffer()
    {
        byte[] wav = ChimeAudioPlayer.SynthesizeWav([(523.25, 0.10), (659.25, 0.15)], amplitude: 0.25);
        Assert.True(wav.Length > 44);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Contains(wav.Skip(44), b => b != 0);
    }
}
