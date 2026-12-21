namespace Enkrateia.Core.Configuration;

/// <summary>
/// Centralized, cross-platform path conventions for Enkrateia runtime data and folder-driven blocklists.
/// Defaults to C:\ProgramData\Enkrateia on Windows and /var/lib/enkrateia on Linux.
/// </summary>
public sealed class EnkrateiaPaths
{
    public const string ValorantExecutableName = "VALORANT-Win64-Shipping.exe";
    public const string NamedPipeName = "Enkrateia.Enforcement.Pipe.v1";

    public string RootDataDirectory { get; }
    public string DatabaseFilePath { get; }
    public string PermanentBlocklistsDirectory { get; }
    public string SealedCheckpointKeyPath { get; }
    public string ValorantPatternsConfigPath { get; }
    public string AllowlistDomainsConfigPath { get; }

    public EnkrateiaPaths(string? rootDataDirectory = null)
    {
        RootDataDirectory = string.IsNullOrWhiteSpace(rootDataDirectory)
            ? GetDefaultRootDirectory()
            : Path.GetFullPath(rootDataDirectory);

        DatabaseFilePath = Path.Combine(RootDataDirectory, "enkrateia.db");
        PermanentBlocklistsDirectory = Path.Combine(RootDataDirectory, "blocklists", "permanent");
        SealedCheckpointKeyPath = Path.Combine(RootDataDirectory, "checkpoint.key.dpapi");
        ValorantPatternsConfigPath = Path.Combine(RootDataDirectory, "config", "valorant-patterns.json");
        AllowlistDomainsConfigPath = Path.Combine(RootDataDirectory, "config", "allowlist-domains.json");
    }

    public static string GetDefaultRootDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(commonAppData))
            {
                commonAppData = @"C:\ProgramData";
            }
            return Path.Combine(commonAppData, "Enkrateia");
        }

        return "/var/lib/enkrateia";
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDataDirectory);
        Directory.CreateDirectory(PermanentBlocklistsDirectory);
        string? configDir = Path.GetDirectoryName(ValorantPatternsConfigPath);
        if (!string.IsNullOrEmpty(configDir))
        {
            Directory.CreateDirectory(configDir);
        }
    }
}
