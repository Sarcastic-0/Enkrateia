using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Enkrateia.Platform.Windows.Games;

/// <summary>
/// Lightweight debounced FileSystemWatcher monitoring Steam steamapps (*.acf), Epic Manifests (*.item),
/// and Riot Games (*.json) so newly downloaded games are detected within seconds.
/// </summary>
public sealed class GameInstallDirectoryWatcher : IDisposable
{
    private readonly Func<Task> _onInstallDetectedAsync;
    private readonly ILogger? _logger;
    private readonly List<FileSystemWatcher> _watchers = [];
    private int _debouncePending;
    private bool _disposed;

    public GameInstallDirectoryWatcher(Func<Task> onInstallDetectedAsync, ILogger? logger = null)
    {
        _onInstallDetectedAsync = onInstallDetectedAsync ?? throw new ArgumentNullException(nameof(onInstallDetectedAsync));
        _logger = logger;
    }

    public void Start()
    {
        if (_disposed || _watchers.Count > 0)
        {
            return;
        }

        // 1. Epic Games Manifests
        TryAddWatcher(@"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests", "*.item");

        // 2. Riot Games Install Registry JSON
        TryAddWatcher(@"C:\ProgramData\Riot Games", "*.json");

        // 3. Steam steamapps library folders
        string? steamRoot = ResolveSteamRoot();
        if (!string.IsNullOrWhiteSpace(steamRoot))
        {
            string mainSteamApps = Path.Combine(steamRoot, "steamapps");
            TryAddWatcher(mainSteamApps, "appmanifest_*.acf");

            string vdfPath = Path.Combine(mainSteamApps, "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                try
                {
                    string vdf = File.ReadAllText(vdfPath);
                    foreach (string libPath in WindowsGameScanner.ParseSteamLibraryPathsFromVdf(vdf))
                    {
                        TryAddWatcher(Path.Combine(libPath, "steamapps"), "appmanifest_*.acf");
                    }
                }
                catch
                {
                }
            }
        }
    }

    private void TryAddWatcher(string directory, string filter)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            watcher.Created += OnManifestFileEvent;
            watcher.Changed += OnManifestFileEvent;
            watcher.Renamed += OnManifestFileEvent;
            _watchers.Add(watcher);

            _logger?.LogInformation("Watching game install manifest directory: {Dir} ({Filter})", directory, filter);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not watch game install directory {Dir}.", directory);
        }
    }

    private void OnManifestFileEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed || Interlocked.CompareExchange(ref _debouncePending, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // 5-second debounce so multi-file manifest writes finish before scanning
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (!_disposed)
                {
                    await _onInstallDetectedAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Error during debounced new-install scan.");
            }
            finally
            {
                Interlocked.Exchange(ref _debouncePending, 0);
            }
        });
    }

    private static string? ResolveSteamRoot()
    {
        try
        {
            using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (hklm?.GetValue("InstallPath") is string p && Directory.Exists(p))
            {
                return p;
            }
        }
        catch
        {
        }

        const string defaultPath = @"C:\Program Files (x86)\Steam";
        return Directory.Exists(defaultPath) ? defaultPath : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (FileSystemWatcher w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch
            {
            }
        }
        _watchers.Clear();
    }
}
