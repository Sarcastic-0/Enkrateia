using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Orchestration;
using Enkrateia.Platform.Windows.Games;
using Enkrateia.Platform.Windows.Hardening;
using Enkrateia.Platform.Windows.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Service;

/// <summary>
/// Background Windows Service host driving EnkrateiaCoordinator, GameInstallDirectoryWatcher,
/// SessionOneUiWatchdog (24/7 UI relaunch), and the ACL-protected NamedPipeIpcServer.
/// </summary>
public sealed class EnkrateiaEnforcementWorker : BackgroundService
{
    private readonly EnkrateiaCoordinator _coordinator;
    private readonly INetworkBlocker _networkBlocker;
    private readonly IProcessBlocker _processBlocker;
    private readonly ITamperGuard _tamperGuard;
    private readonly ILogger<EnkrateiaEnforcementWorker> _logger;
    private NamedPipeIpcServer? _ipcServer;
    private GameInstallDirectoryWatcher? _installWatcher;
    private SessionOneUiWatchdog? _uiWatchdog;

    public EnkrateiaEnforcementWorker(
        EnkrateiaCoordinator coordinator,
        INetworkBlocker networkBlocker,
        IProcessBlocker processBlocker,
        ITamperGuard tamperGuard,
        ILogger<EnkrateiaEnforcementWorker> logger)
    {
        _coordinator = coordinator;
        _networkBlocker = networkBlocker;
        _processBlocker = processBlocker;
        _tamperGuard = tamperGuard;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Enkrateia Privileged Enforcement Service starting...");

        await _tamperGuard.HardenServiceProtectionAsync(Program.WindowsServiceName, stoppingToken).ConfigureAwait(false);
        await _coordinator.InitializeAsync(stoppingToken).ConfigureAwait(false);

        _ipcServer = new NamedPipeIpcServer(
            handler: _coordinator.HandleIpcRequestAsync,
            pipeName: EnkrateiaPaths.NamedPipeName,
            applySystemPipeSecurityAcl: true,
            logger: _logger);
        _ipcServer.Start(stoppingToken);

        _installWatcher = new GameInstallDirectoryWatcher(
            onInstallDetectedAsync: () => _coordinator.TriggerNewInstallScanAsync(stoppingToken),
            logger: _logger);
        _installWatcher.Start();

        string uiExePath = Path.Combine(AppContext.BaseDirectory, "Enkrateia.UI.exe");
        _uiWatchdog = new SessionOneUiWatchdog(uiExePath, _logger);
        _uiWatchdog.Start(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await _coordinator.StepTickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during Enkrateia 1-second enforcement tick.");
                }
            }
        }
        finally
        {
            if (_uiWatchdog is not null)
            {
                await _uiWatchdog.DisposeAsync().ConfigureAwait(false);
            }

            _installWatcher?.Dispose();

            if (_ipcServer is not null)
            {
                await _ipcServer.DisposeAsync().ConfigureAwait(false);
            }

            if (_processBlocker is IAsyncDisposable asyncProcessBlocker)
            {
                await asyncProcessBlocker.DisposeAsync().ConfigureAwait(false);
            }

            // Safely restores original Windows network adapter DNS settings before stopping the 127.0.0.1:53 sinkhole
            if (_networkBlocker is IAsyncDisposable asyncNetworkBlocker)
            {
                await asyncNetworkBlocker.DisposeAsync().ConfigureAwait(false);
            }

            _logger.LogInformation("Enkrateia Privileged Enforcement Service stopped cleanly.");
        }
    }
}
