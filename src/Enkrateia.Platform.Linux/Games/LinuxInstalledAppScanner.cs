using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;

namespace Enkrateia.Platform.Linux.Games;

/// <summary>
/// Scans installed Linux desktop applications (.desktop entries) and games (Steam/Lutris/Heroic)
/// for NewInstallDetector delta tracking.
/// </summary>
public sealed class LinuxInstalledAppScanner : IInstalledAppScanner
{
    private readonly IGameScanner _gameScanner;
    private readonly string _homeDirectory;

    public LinuxInstalledAppScanner(IGameScanner gameScanner, string? homeDirectory = null)
    {
        _gameScanner = gameScanner;
        _homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
    }

    public async Task<IReadOnlyList<InstalledAppCandidate>> ScanInstalledDesktopAppsAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new List<InstalledAppCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<DetectedGame> games = await _gameScanner
            .ScanInstalledGamesAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (DetectedGame g in games)
        {
            if (seen.Add(g.ExecutableName))
            {
                results.Add(new InstalledAppCandidate(
                    g.DisplayName,
                    g.ExecutableName,
                    g.ExecutablePath,
                    g.PlatformSource,
                    IsGame: true,
                    IsValorant: false));
            }
        }

        string[] desktopDirs =
        [
            Path.Combine(_homeDirectory, ".local", "share", "applications"),
            "/usr/share/applications"
        ];

        foreach (string dir in desktopDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.desktop"))
            {
                InstalledAppCandidate? app = TryParseDesktopApp(file);
                if (app is not null && seen.Add(app.ExecutableName))
                {
                    results.Add(app);
                }
            }
        }

        return results;
    }

    private static InstalledAppCandidate? TryParseDesktopApp(string desktopFile)
    {
        try
        {
            string? name = null;
            string? exec = null;
            bool isGame = false;
            bool noDisplay = false;

            foreach (string raw in File.ReadAllLines(desktopFile))
            {
                string line = raw.Trim();
                if (line.Equals("NoDisplay=true", StringComparison.OrdinalIgnoreCase)) noDisplay = true;
                else if (line.StartsWith("Name=", StringComparison.Ordinal) && name is null) name = line[5..].Trim();
                else if (line.StartsWith("Exec=", StringComparison.Ordinal) && exec is null) exec = line[5..].Trim();
                else if (line.StartsWith("Categories=", StringComparison.Ordinal) && line.Contains("Game", StringComparison.OrdinalIgnoreCase)) isGame = true;
            }

            if (noDisplay || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exec)) return null;
            string token = exec.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].Trim('"');
            string exe = Path.GetFileName(token);
            if (string.IsNullOrWhiteSpace(exe) || exe is "env" or "sh" or "bash" or "xdg-open") return null;

            return new InstalledAppCandidate(name, exe, token, "XDG-Desktop", IsGame: isGame, IsValorant: false);
        }
        catch
        {
            return null;
        }
    }
}
