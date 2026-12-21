using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.Platform.Linux.Blocking;
using Enkrateia.Platform.Linux.Games;
using Enkrateia.Platform.Linux.Hardening;
using Enkrateia.Platform.Linux.Ipc;
using Enkrateia.Platform.Linux.Network;
using Enkrateia.Platform.Linux.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Daemon;

public static class Program
{
    public static async Task Main(string[] args)
    {
        IHostBuilder builder = Host.CreateDefaultBuilder(args)
            .ConfigureServices((_, services) =>
            {
                string? customDataDir = Environment.GetEnvironmentVariable("ENKRATEIA_DATA_DIR");
                var paths = new EnkrateiaPaths(customDataDir);
                paths.EnsureDirectoriesExist();

                services.AddSingleton(paths);
                services.AddSingleton(new SqliteConnectionFactory(paths.DatabaseFilePath));
                services.AddSingleton<IEnkrateiaRepository, SqliteEnkrateiaRepository>();
                services.AddSingleton<IMonotonicClock, SystemMonotonicClock>();
                services.AddSingleton<ICheckpointKeyProtector>(new LinuxCheckpointKeyProtector(paths.SealedCheckpointKeyPath));
                services.AddSingleton<MonotonicSessionTimer>();
                services.AddSingleton(_ => new RotatingLockoutEngine(RotatingLockoutEngine.DefaultRotationInterval));
                services.AddSingleton<EnforcementStateMachine>();
                services.AddSingleton<PermanentDomainListParser>();

                string hostsPath = Environment.GetEnvironmentVariable("ENKRATEIA_HOSTS_PATH") ?? "/etc/hosts";
                services.AddSingleton(new LinuxHostsFileManager(hostsPath));
                services.AddSingleton<LinuxProcessBlocker>();
                services.AddSingleton<IProcessBlocker>(sp => sp.GetRequiredService<LinuxProcessBlocker>());
                services.AddSingleton<INetworkBlocker, LinuxNetworkBlocker>();
                services.AddSingleton<IValorantStateDetector, NullValorantStateDetector>();
                services.AddSingleton<IGameScanner, LinuxGameScanner>();
                services.AddSingleton<IInstalledAppScanner, LinuxInstalledAppScanner>();
                services.AddSingleton<NewInstallDetector>();
                services.AddSingleton<ITamperGuard, LinuxTamperGuard>();
                services.AddSingleton<SelfMaintenanceService>();
                services.AddSingleton<EnkrateiaCoordinator>();
                services.AddHostedService<LinuxDaemonWorker>();
            });

        using IHost host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
    }
}

public sealed class LinuxDaemonWorker : BackgroundService
{
    private readonly EnkrateiaCoordinator _coordinator;
    private readonly LinuxProcessBlocker _processBlocker;
    private readonly ILogger<LinuxDaemonWorker> _logger;
    private UnixDomainSocketIpcServer? _ipcServer;

    public LinuxDaemonWorker(
        EnkrateiaCoordinator coordinator,
        LinuxProcessBlocker processBlocker,
        ILogger<LinuxDaemonWorker> logger)
    {
        _coordinator = coordinator;
        _processBlocker = processBlocker;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Enkrateia.Daemon (Linux) starting...");
        await _coordinator.InitializeAsync(stoppingToken).ConfigureAwait(false);
        _processBlocker.StartWatchdog();

        string socketPath = Environment.GetEnvironmentVariable("ENKRATEIA_SOCKET_PATH")
                            ?? UnixDomainSocketIpcServer.DefaultSocketPath;

        _ipcServer = new UnixDomainSocketIpcServer(
            (req, ct) => _coordinator.HandleIpcRequestAsync(req, ct),
            socketPath,
            _logger);
        _ipcServer.Start();

        _logger.LogInformation("Enkrateia.Daemon listening on Unix socket {SocketPath}.", socketPath);

        using var tickTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await tickTimer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await _coordinator.StepTickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Transient error during Linux enforcement tick.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_ipcServer is not null)
            {
                await _ipcServer.DisposeAsync().ConfigureAwait(false);
            }
            _processBlocker.Dispose();
        }
    }
}
