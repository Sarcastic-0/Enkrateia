using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Orchestration;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Enkrateia.Platform.Windows.Blocking;
using Enkrateia.Platform.Windows.Games;
using Enkrateia.Platform.Windows.Hardening;
using Enkrateia.Platform.Windows.Network;
using Enkrateia.Platform.Windows.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Service;

public static class Program
{
    public const string WindowsServiceName = "EnkrateiaService";

    public static async Task Main(string[] args)
    {
        IHostBuilder builder = Host.CreateDefaultBuilder(args)
            .UseWindowsService(options =>
            {
                options.ServiceName = WindowsServiceName;
            })
            .ConfigureServices((hostContext, services) =>
            {
                string? customDataDir = Environment.GetEnvironmentVariable("ENKRATEIA_DATA_DIR");
                var paths = new EnkrateiaPaths(customDataDir);
                paths.EnsureDirectoriesExist();

                string stubExePath = Path.Combine(AppContext.BaseDirectory, "Enkrateia.BlockedStub.exe");
                string dnsBackupPath = Path.Combine(paths.RootDataDirectory, "original-dns-backup.json");

                // Allow dev fallback if config/*.json is next to executable instead of ProgramData
                string patternsPath = File.Exists(paths.ValorantPatternsConfigPath)
                    ? paths.ValorantPatternsConfigPath
                    : Path.Combine(AppContext.BaseDirectory, "config", "valorant-patterns.json");

                string allowlistPath = File.Exists(paths.AllowlistDomainsConfigPath)
                    ? paths.AllowlistDomainsConfigPath
                    : Path.Combine(AppContext.BaseDirectory, "config", "allowlist-domains.json");
                IReadOnlyList<string> allowlistDomains = AllowlistDomainsLoader.Load(allowlistPath);

                services.AddSingleton(paths);
                services.AddSingleton(new SqliteConnectionFactory(paths.DatabaseFilePath));
                services.AddSingleton<IEnkrateiaRepository, SqliteEnkrateiaRepository>();
                services.AddSingleton<IMonotonicClock, SystemMonotonicClock>();
                services.AddSingleton<ICheckpointKeyProtector>(new WindowsDpapiCheckpointKeyProtector(paths.SealedCheckpointKeyPath));
                services.AddSingleton<MonotonicSessionTimer>();
                services.AddSingleton(_ => new RotatingLockoutEngine(RotatingLockoutEngine.DefaultRotationInterval));
                services.AddSingleton<EnforcementStateMachine>();
                services.AddSingleton<PermanentDomainListParser>();

                services.AddSingleton<LocalDnsSinkholeServer>(sp =>
                    new LocalDnsSinkholeServer(
                        initialAllowlistDomains: allowlistDomains,
                        logger: sp.GetRequiredService<ILogger<LocalDnsSinkholeServer>>()));
                services.AddSingleton<WindowsDnsAdapterManager>(sp =>
                    new WindowsDnsAdapterManager(dnsBackupPath, sp.GetRequiredService<ILogger<WindowsDnsAdapterManager>>()));
                services.AddSingleton<HostsFileManager>(sp =>
                    new HostsFileManager(logger: sp.GetRequiredService<ILogger<HostsFileManager>>()));
                services.AddSingleton<FirewallAndDohManager>(sp =>
                    new FirewallAndDohManager(sp.GetRequiredService<ILogger<FirewallAndDohManager>>()));

                services.AddSingleton<INetworkBlocker, WindowsCompositeNetworkBlocker>(sp =>
                    new WindowsCompositeNetworkBlocker(
                        sp.GetRequiredService<LocalDnsSinkholeServer>(),
                        sp.GetRequiredService<WindowsDnsAdapterManager>(),
                        sp.GetRequiredService<HostsFileManager>(),
                        sp.GetRequiredService<FirewallAndDohManager>(),
                        manageSystemAdapterDns: true,
                        logger: sp.GetRequiredService<ILogger<WindowsCompositeNetworkBlocker>>()));

                services.AddSingleton<IProcessBlocker, IfeoAndWatchdogProcessBlocker>(sp =>
                    new IfeoAndWatchdogProcessBlocker(
                        blockedStubExePath: stubExePath,
                        logger: sp.GetRequiredService<ILogger<IfeoAndWatchdogProcessBlocker>>()));

                services.AddSingleton<IValorantStateDetector>(sp =>
                    new PassiveValorantStateDetector(
                        patternConfigJsonPath: patternsPath,
                        logger: sp.GetRequiredService<ILogger<PassiveValorantStateDetector>>()));

                services.AddSingleton<IGameScanner>(sp =>
                    new WindowsGameScanner(logger: sp.GetRequiredService<ILogger<WindowsGameScanner>>()));

                services.AddSingleton<IInstalledAppScanner>(sp =>
                    new WindowsInstalledAppScanner(logger: sp.GetRequiredService<ILogger<WindowsInstalledAppScanner>>()));

                services.AddSingleton<NewInstallDetector>(sp =>
                    new NewInstallDetector(
                        sp.GetRequiredService<IGameScanner>(),
                        sp.GetRequiredService<IInstalledAppScanner>(),
                        sp.GetRequiredService<IEnkrateiaRepository>()));

                services.AddSingleton<ITamperGuard>(sp =>
                    new WindowsTamperGuard(sp.GetRequiredService<ILogger<WindowsTamperGuard>>()));

                services.AddSingleton<SelfMaintenanceService>(sp =>
                    new SelfMaintenanceService(
                        sp.GetRequiredService<EnkrateiaPaths>(),
                        sp.GetRequiredService<IEnkrateiaRepository>(),
                        sp.GetRequiredService<IProcessBlocker>(),
                        sp.GetRequiredService<INetworkBlocker>(),
                        sp.GetRequiredService<IMonotonicClock>(),
                        sp.GetRequiredService<ILogger<SelfMaintenanceService>>()));

                services.AddSingleton<EnkrateiaCoordinator>(sp =>
                    new EnkrateiaCoordinator(
                        sp.GetRequiredService<EnkrateiaPaths>(),
                        sp.GetRequiredService<SqliteConnectionFactory>(),
                        sp.GetRequiredService<IEnkrateiaRepository>(),
                        sp.GetRequiredService<IProcessBlocker>(),
                        sp.GetRequiredService<INetworkBlocker>(),
                        sp.GetRequiredService<IValorantStateDetector>(),
                        sp.GetRequiredService<IGameScanner>(),
                        sp.GetRequiredService<ITamperGuard>(),
                        sp.GetRequiredService<PermanentDomainListParser>(),
                        sp.GetRequiredService<EnforcementStateMachine>(),
                        sp.GetRequiredService<IMonotonicClock>(),
                        sp.GetRequiredService<ILogger<EnkrateiaCoordinator>>(),
                        sp.GetRequiredService<NewInstallDetector>(),
                        sp.GetRequiredService<SelfMaintenanceService>()));

                services.AddHostedService<EnkrateiaEnforcementWorker>();
            });

        using IHost host = builder.Build();
        await host.RunAsync();
    }
}
