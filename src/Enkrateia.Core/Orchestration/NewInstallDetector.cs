using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;
using Enkrateia.Core.Persistence;

namespace Enkrateia.Core.Orchestration;

/// <summary>
/// OS-agnostic background install delta detector:
/// - Newly installed games (Steam, Epic, Riot) are auto-added to Tier 2 (Games) immediately.
/// - Newly installed non-game desktop apps are queued into PendingReview for the UI review inbox.
/// </summary>
public sealed class NewInstallDetector
{
    private readonly IGameScanner _gameScanner;
    private readonly IInstalledAppScanner _desktopAppScanner;
    private readonly IEnkrateiaRepository _repository;

    public NewInstallDetector(
        IGameScanner gameScanner,
        IInstalledAppScanner desktopAppScanner,
        IEnkrateiaRepository repository)
    {
        _gameScanner = gameScanner ?? throw new ArgumentNullException(nameof(gameScanner));
        _desktopAppScanner = desktopAppScanner ?? throw new ArgumentNullException(nameof(desktopAppScanner));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public async Task<NewInstallScanResult> ScanForNewInstallsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<KnownInstalledApp> existingKnown = await _repository
            .GetAllKnownInstalledAppsAsync(cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<BlockedAppRule> existingRules = await _repository
            .GetAppRulesAsync(null, cancellationToken)
            .ConfigureAwait(false);

        bool isInitialBaselineSeed = existingKnown.Count == 0;

        var knownExeSet = new HashSet<string>(
            existingKnown.Select(k => k.ExecutableName),
            StringComparer.OrdinalIgnoreCase);
        var ruledExeSet = new HashSet<string>(
            existingRules.Select(r => r.ExecutableName),
            StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<DetectedGame> detectedGames = await _gameScanner
            .ScanInstalledGamesAsync(cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<InstalledAppCandidate> desktopApps = await _desktopAppScanner
            .ScanInstalledDesktopAppsAsync(cancellationToken)
            .ConfigureAwait(false);

        var newlyAutoBlockedGames = new List<KnownInstalledApp>();
        var newlyQueuedApps = new List<KnownInstalledApp>();

        // 1. Process all detected games first (games ALWAYS take precedence over generic desktop app entries)
        var seenThisScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DetectedGame game in detectedGames)
        {
            string exe = Path.GetFileName(game.ExecutableName.Trim());
            if (string.IsNullOrWhiteSpace(exe) || !seenThisScan.Add(exe))
            {
                continue;
            }

            if (knownExeSet.Contains(exe))
            {
                continue;
            }

            // Auto-add newly discovered game to Tier 2 (Game) immediately!
            if (!ruledExeSet.Contains(exe))
            {
                await _repository.UpsertAppRuleAsync(
                    AppCategoryTier.Game,
                    game.DisplayName,
                    exe,
                    game.ExecutablePath,
                    $"AutoDetect:{game.PlatformSource}",
                    isEnabled: true,
                    cancellationToken).ConfigureAwait(false);
                ruledExeSet.Add(exe);
            }

            KnownInstalledApp savedGame = await _repository.UpsertKnownInstalledAppAsync(
                game.DisplayName,
                exe,
                game.ExecutablePath,
                game.PlatformSource,
                isGame: true,
                reviewStatus: KnownAppReviewStatus.AutoAddedGame,
                cancellationToken).ConfigureAwait(false);

            knownExeSet.Add(exe);
            if (!isInitialBaselineSeed)
            {
                newlyAutoBlockedGames.Add(savedGame);
            }
        }

        // 2. Process installed non-game desktop applications
        foreach (InstalledAppCandidate app in desktopApps)
        {
            string exe = Path.GetFileName(app.ExecutableName.Trim());
            if (string.IsNullOrWhiteSpace(exe) || !seenThisScan.Add(exe) || knownExeSet.Contains(exe))
            {
                continue;
            }

            KnownAppReviewStatus status;
            if (ruledExeSet.Contains(exe))
            {
                status = KnownAppReviewStatus.Classified;
            }
            else if (isInitialBaselineSeed)
            {
                // Baseline existing PC software silently so the user isn't spammed with 80 pre-installed apps on v2.0 upgrade
                status = KnownAppReviewStatus.Ignored;
            }
            else
            {
                status = KnownAppReviewStatus.PendingReview;
            }

            KnownInstalledApp savedApp = await _repository.UpsertKnownInstalledAppAsync(
                app.DisplayName,
                exe,
                app.ExecutablePath,
                app.Source,
                isGame: false,
                reviewStatus: status,
                cancellationToken).ConfigureAwait(false);

            knownExeSet.Add(exe);
            if (status == KnownAppReviewStatus.PendingReview)
            {
                newlyQueuedApps.Add(savedApp);
            }
        }

        return new NewInstallScanResult(
            NewlyAutoBlockedGames: newlyAutoBlockedGames,
            NewlyQueuedNonGameApps: newlyQueuedApps,
            TotalKnownApps: knownExeSet.Count);
    }
}
