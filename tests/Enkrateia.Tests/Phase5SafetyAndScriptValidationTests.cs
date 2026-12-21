using System.Text.RegularExpressions;
using Xunit;

namespace Enkrateia.Tests;

public sealed class Phase5SafetyAndScriptValidationTests
{
    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void SourceTree_StrictlyAdheresToVanguardAntiCheatZeroMemoryReadRule()
    {
        string srcRoot = Path.Combine(GetRepoRoot(), "src");
        string[] csFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(csFiles);

        // Strip single-line and multi-line comments, then assert zero usage of forbidden memory/injection APIs
        var commentStripper = new Regex(@"//.*?$|/\*.*?\*/", RegexOptions.Multiline | RegexOptions.Singleline);
        string[] forbiddenApis =
        [
            "ReadProcessMemory",
            "WriteProcessMemory",
            "PROCESS_VM_READ",
            "PROCESS_VM_WRITE",
            "PROCESS_VM_OPERATION",
            "CreateRemoteThread",
            "VirtualAllocEx",
            "SetWindowsHookEx"
        ];

        foreach (string file in csFiles)
        {
            string raw = File.ReadAllText(file);
            string codeOnly = commentStripper.Replace(raw, string.Empty);

            foreach (string api in forbiddenApis)
            {
                Assert.DoesNotContain(api, codeOnly, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void BreakWarningHud_DeclaresNonActivatingClickThroughExtendedStyles_AndInstallScriptsExist()
    {
        string repoRoot = GetRepoRoot();

        string hudCode = File.ReadAllText(Path.Combine(repoRoot, "src", "Enkrateia.UI", "Windows", "BreakWarningHudWindow.xaml.cs"));
        Assert.Contains("0x08000000", hudCode); // WS_EX_NOACTIVATE
        Assert.Contains("0x00000020", hudCode); // WS_EX_TRANSPARENT
        Assert.Contains("0x00000080", hudCode); // WS_EX_TOOLWINDOW

        string installScript = Path.Combine(repoRoot, "scripts", "install-enkrateia.ps1");
        string uninstallScript = Path.Combine(repoRoot, "scripts", "uninstall-cleanup.ps1");
        string permanentList = Path.Combine(repoRoot, "blocklists", "permanent", "stevenblack-permanent.txt");

        Assert.True(File.Exists(installScript));
        Assert.True(File.Exists(uninstallScript));
        Assert.True(File.Exists(permanentList));

        string uninstallContent = File.ReadAllText(uninstallScript);
        Assert.Contains("Set-DnsClientServerAddress", uninstallContent);
        Assert.Contains("-ResetServerAddresses", uninstallContent);
        Assert.Contains("# >>> ENKRATEIA PERMANENT <<<", uninstallContent);
        Assert.Contains("# >>> ENKRATEIA SESSION <<<", uninstallContent);
        Assert.Contains("Image File Execution Options", uninstallContent);

        string installContent = File.ReadAllText(installScript);
        Assert.Contains("-StartupType Automatic", installContent);
        Assert.Contains("--minimized", installContent);

        string compositeBlocker = File.ReadAllText(Path.Combine(
            repoRoot, "src", "Enkrateia.Platform.Windows", "Network", "WindowsCompositeNetworkBlocker.cs"));
        Assert.Contains("NetworkChange.NetworkAddressChanged", compositeBlocker);
        Assert.Contains("TimeSpan.FromSeconds(30)", compositeBlocker);
    }
}
