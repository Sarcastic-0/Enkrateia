using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Enkrateia.Core.Updating;
using Xunit;

namespace Enkrateia.Tests;

public sealed class WakeUpGateAndUpdaterV3Tests
{
    [Fact]
    public void DormancyStateTracker_TransitionsActiveToDormantToGateOnFirstInput()
    {
        var tracker = new DormancyStateTracker();
        Assert.Equal(45, tracker.DormancyThresholdMinutes);
        DateTimeOffset t0 = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

        // 44m idle -> still Active
        DormancyTickResult r1 = tracker.EvaluateSample(TimeSpan.FromMinutes(44), EnforcementState.Idle, t0);
        Assert.Equal(DormancyPhase.Active, r1.Phase);
        Assert.False(r1.ShouldShowWakeUpGate);

        // 45m idle -> enters Dormant (does not pop gate yet while user is still away!)
        DormancyTickResult r2 = tracker.EvaluateSample(TimeSpan.FromMinutes(45), EnforcementState.Idle, t0.AddMinutes(1));
        Assert.Equal(DormancyPhase.Dormant, r2.Phase);
        Assert.False(r2.ShouldShowWakeUpGate);

        // Very first mouse move or keystroke (idle drops to 0.2s) -> immediately triggers Wake-Up Intent Gate!
        DormancyTickResult r3 = tracker.EvaluateSample(TimeSpan.FromMilliseconds(200), EnforcementState.Idle, t0.AddMinutes(2));
        Assert.Equal(DormancyPhase.GatePending, r3.Phase);
        Assert.True(r3.ShouldShowWakeUpGate);

        // Selecting a mode resets cleanly back to Active
        tracker.ConfirmSessionModeSelected();
        Assert.Equal(DormancyPhase.Active, tracker.CurrentPhase);
    }

    [Theory]
    [InlineData(EnforcementState.StudyLocked)]
    [InlineData(EnforcementState.DopamineBreak)]
    [InlineData(EnforcementState.BreakEndingWarning)]
    [InlineData(EnforcementState.MatchGracePeriod)]
    public void DormancyStateTracker_NeverTriggersDuringActiveSession(EnforcementState activeState)
    {
        var tracker = new DormancyStateTracker { DormancyThresholdMinutes = 15 };
        DateTimeOffset now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        DormancyTickResult r1 = tracker.EvaluateSample(TimeSpan.FromHours(2), activeState, now);
        Assert.Equal(DormancyPhase.Active, r1.Phase);
        Assert.False(r1.ShouldShowWakeUpGate);

        tracker.OnSystemSuspendOrLock(now);
        Assert.False(tracker.OnSystemResumeOrUnlock(activeState, now.AddHours(2)));
    }

    [Fact]
    public void DormancyStateTracker_ClampsSkipBetween15And90Minutes_AndRetriggersOnExpiryInIdle()
    {
        var tracker = new DormancyStateTracker { DormancyThresholdMinutes = 30 };
        DateTimeOffset t0 = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

        // Lower bound clamp: 5m -> 15m
        Assert.Equal(15, tracker.ConfirmSkip(5, t0));
        // Upper bound clamp: 240m -> 90m
        Assert.Equal(90, tracker.ConfirmSkip(240, t0));
        Assert.Equal(DormancyPhase.SkipWindowActive, tracker.CurrentPhase);

        // 89 minutes later -> still inside skip window, no gate
        DormancyTickResult rMid = tracker.EvaluateSample(TimeSpan.Zero, EnforcementState.Idle, t0.AddMinutes(89));
        Assert.Equal(DormancyPhase.SkipWindowActive, rMid.Phase);
        Assert.False(rMid.ShouldShowWakeUpGate);
        Assert.Equal(TimeSpan.FromMinutes(1), rMid.SkipRemaining);

        // 90 minutes later while still IDLE -> gate reappears automatically!
        DormancyTickResult rExp = tracker.EvaluateSample(TimeSpan.Zero, EnforcementState.Idle, t0.AddMinutes(90));
        Assert.Equal(DormancyPhase.GatePending, rExp.Phase);
        Assert.True(rExp.ShouldShowWakeUpGate);
    }

    [Fact]
    public void DormancyStateTracker_SuspendAndResumeTriggersOnlyAfterThresholdInIdle()
    {
        var tracker = new DormancyStateTracker { DormancyThresholdMinutes = 45 };
        DateTimeOffset t0 = new(2026, 12, 21, 1, 0, 0, TimeSpan.Zero);

        // Short 10m lock -> does not trigger gate
        tracker.OnSystemSuspendOrLock(t0);
        Assert.False(tracker.OnSystemResumeOrUnlock(EnforcementState.Idle, t0.AddMinutes(10)));

        // Overnight 6h sleep -> triggers gate immediately on resume/unlock!
        tracker.OnSystemSuspendOrLock(t0.AddHours(1));
        Assert.True(tracker.OnSystemResumeOrUnlock(EnforcementState.Idle, t0.AddHours(7)));
        Assert.Equal(DormancyPhase.GatePending, tracker.CurrentPhase);
    }

    [Fact]
    public void GitHubReleaseUpdater_UsesZeroConfigOfficialRepo_AndSelectsWinX64ZipAsset()
    {
        Assert.Equal("3.1.0", GitHubReleaseUpdater.CurrentAppVersion);
        Assert.Equal("3.1.0", GitHubReleaseUpdater.GetCurrentVersionString());
        Assert.True(GitHubReleaseUpdater.TryBuildLatestReleaseApiUrl(GitHubReleaseUpdater.OfficialGitHubRepo, out string apiUrl));
        Assert.StartsWith("https://api.github.com/repos/", apiUrl);
        Assert.EndsWith("/releases/latest", apiUrl);

        const string releaseJson = """
        {
          "tag_name": "v3.2.0",
          "html_url": "https://github.com/Sarcastic-0/Enkrateia/releases/tag/v3.2.0",
          "assets": [
            { "name": "checksums.txt", "browser_download_url": "https://example.com/checksums.txt" },
            { "name": "Enkrateia-source.zip", "browser_download_url": "https://example.com/Enkrateia-source.zip" },
            { "name": "Enkrateia-v3.2.0-win-x64.zip", "browser_download_url": "https://example.com/Enkrateia-v3.2.0-win-x64.zip" }
          ]
        }
        """;

        UpdateCheckResult parsed = GitHubReleaseUpdater.ParseReleaseJson(releaseJson, GitHubReleaseUpdater.CurrentAppVersion);
        Assert.True(parsed.UpdateAvailable);
        Assert.Equal("v3.2.0", parsed.LatestVersion);
        Assert.Equal("https://example.com/Enkrateia-v3.2.0-win-x64.zip", parsed.DownloadAssetUrl);
    }
}
