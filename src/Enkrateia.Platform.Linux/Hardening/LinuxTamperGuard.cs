using Enkrateia.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Linux.Hardening;

/// <summary>
/// Enforces root-only (0700) permissions on /var/lib/enkrateia/ so unprivileged desktop users cannot alter SQLite state or permanent blocklists.
/// </summary>
public sealed class LinuxTamperGuard : ITamperGuard
{
    private readonly ILogger? _logger;

    public LinuxTamperGuard(ILogger? logger = null)
    {
        _logger = logger;
    }

    public Task EnforceDataDirectoryAclsAsync(string dataDirectoryPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dataDirectoryPath) || !OperatingSystem.IsLinux())
        {
            return Task.CompletedTask;
        }

        try
        {
            Directory.CreateDirectory(dataDirectoryPath);
            File.SetUnixFileMode(
                dataDirectoryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _logger?.LogInformation("Applied root-only 0700 permissions to {Directory}.", dataDirectoryPath);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Skipping chmod 0700 on {Directory}.", dataDirectoryPath);
        }

        return Task.CompletedTask;
    }

    public Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
