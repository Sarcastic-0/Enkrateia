using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Enkrateia.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Hardening;

/// <summary>
/// Enforces strict NTFS SYSTEM-only write ACLs on C:\ProgramData\Enkrateia\ (including blocklists\permanent\ and enkrateia.db)
/// and configures Windows Service Manager (SCM) auto-restart failure actions + Service DACL hardening.
/// </summary>
public sealed class WindowsTamperGuard : ITamperGuard
{
    private readonly ILogger? _logger;

    public WindowsTamperGuard(ILogger? logger = null)
    {
        _logger = logger;
    }

    public Task EnforceDataDirectoryAclsAsync(string rootDataDirectory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootDataDirectory))
        {
            return Task.CompletedTask;
        }

        try
        {
            var dirInfo = new DirectoryInfo(rootDataDirectory);
            if (!dirInfo.Exists)
            {
                dirInfo.Create();
            }

            DirectorySecurity security = dirInfo.GetAccessControl();
            // Disable inheritance and remove inherited user write permissions
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (FileSystemAccessRule existingRule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                security.RemoveAccessRuleSpecific(existingRule);
            }

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            // NT AUTHORITY\SYSTEM: FullControl (sole writer of SQLite DB, checkpoints, and deployed blocklists/permanent/)
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            // BUILTIN\Administrators & Users: ReadAndExecute only (must stop/uninstall via admin script to mutate)
            security.AddAccessRule(new FileSystemAccessRule(
                adminsSid,
                FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            security.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
            _logger?.LogInformation("Applied strict SYSTEM-only write NTFS ACLs to {Directory}.", rootDataDirectory);
        }
        catch (UnauthorizedAccessException)
        {
            _logger?.LogDebug("Skipping NTFS ACL lockdown on {Directory} (not running as SYSTEM/Admin).", rootDataDirectory);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply NTFS ACLs on {Directory}.", rootDataDirectory);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// IDLE Service SDDL: LocalSystem full control; Administrators full control; Interactive Users read/status only.
    /// </summary>
    public const string IdleServiceSddl = "D:(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRRCWDWO;;;BA)(A;;CCLCLORC;;;IU)";

    /// <summary>
    /// STUDY_LOCKED Service SDDL: strips Stop (WP), Pause (SW), ChangeConfig (DC), and Delete (SD) from BUILTIN\Administrators
    /// so impulsive Stop-Service fails mid-session, while LocalSystem retains full control to auto-restore IDLE rights at 00:00:00.
    /// </summary>
    public const string LockedServiceSddl = "D:(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCLORCWDWO;;;BA)(A;;CCLCLORC;;;IU)";

    public async Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return;
        }

        // 1. Configure immediate auto-restart on service crash/termination (1s / 2s / 5s)
        await RunScAsync(
            $"failure \"{serviceName}\" reset= 86400 actions= restart/1000/restart/2000/restart/5000",
            cancellationToken).ConfigureAwait(false);
        await RunScAsync(
            $"failureflag \"{serviceName}\" 1",
            cancellationToken).ConfigureAwait(false);

        // 2. Apply baseline IDLE Service DACL
        await RunScAsync($"sdset \"{serviceName}\" {IdleServiceSddl}", cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSessionServiceStopLockAsync(
        string serviceName,
        bool locked,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return;
        }

        string sddl = locked ? LockedServiceSddl : IdleServiceSddl;
        await RunScAsync($"sdset \"{serviceName}\" {sddl}", cancellationToken).ConfigureAwait(false);
        _logger?.LogInformation(
            "Updated Service DACL for {ServiceName}: Admin Stop {State}.",
            serviceName,
            locked ? "LOCKED (STUDY_LOCKED)" : "RESTORED (IDLE)");
    }

    private static async Task RunScAsync(string arguments, CancellationToken token)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync(token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }
}
