using Enkrateia.Core.DomainParsing;
using Enkrateia.UI.Guard;
using Microsoft.Win32;
using Xunit;

namespace Enkrateia.Tests;

public sealed class UniversalBrowserDiscoveryTests
{
    [Theory]
    [InlineData("\"C:\\Program Files\\Arc\\Arc.exe\" -- \"%1\"", true, "arc")]
    [InlineData("C:\\Users\\Test\\AppData\\Local\\Programs\\Opera GX\\opera_gx.exe %1", true, "opera_gx")]
    [InlineData("\"C:\\Program Files\\Pale Moon\\pale moon.exe\" -url \"%1\"", true, "pale moon")]
    [InlineData("\"C:\\Windows\\explorer.exe\" \"%1\"", false, "")]
    [InlineData("\"C:\\Program Files\\Enkrateia\\Enkrateia.UI.exe\"", false, "")]
    public void InstalledBrowserScanner_ExtractsBrowserProcessNameFromCommandLine(
        string commandLine,
        bool expectedSuccess,
        string expectedProcessName)
    {
        bool ok = InstalledBrowserScanner.TryExtractProcessNameFromCommand(commandLine, out string proc);
        Assert.Equal(expectedSuccess, ok);
        if (expectedSuccess)
        {
            Assert.Equal(expectedProcessName, proc);
        }
    }

    [Fact]
    public void InstalledBrowserScanner_DiscoversStartMenuInternetAndRegisteredAppsHttpHandlers_AndUpdatesGuard()
    {
        string testRoot = @"Software\EnkrateiaTests_Browsers_" + Guid.NewGuid().ToString("N");
        string startMenuKey = $@"{testRoot}\StartMenuInternet";
        string regAppsKey = $@"{testRoot}\RegisteredApplications";
        string novaCapsPath = $@"{testRoot}\NovaBrowser\Capabilities";
        string classesSubKey = $@"{testRoot}\Classes";

        try
        {
            // 1. Seed StartMenuInternet browser (floorpcustom.exe)
            using (RegistryKey cmd = Registry.CurrentUser.CreateSubKey($@"{startMenuKey}\FloorpCustom\shell\open\command", writable: true))
            {
                cmd.SetValue(null, "\"C:\\Browsers\\FloorpCustom\\floorpcustom.exe\" -osint -url \"%1\"");
            }

            // 2. Seed RegisteredApplications -> Capabilities\URLAssociations (https -> NovaHTML) -> Classes\NovaHTML\shell\open\command
            using (RegistryKey regApps = Registry.CurrentUser.CreateSubKey(regAppsKey, writable: true))
            {
                regApps.SetValue("NovaBrowser", novaCapsPath);
            }
            using (RegistryKey urlAssoc = Registry.CurrentUser.CreateSubKey($@"{novaCapsPath}\URLAssociations", writable: true))
            {
                urlAssoc.SetValue("http", "NovaHTML");
                urlAssoc.SetValue("https", "NovaHTML");
            }
            using (RegistryKey progCmd = Registry.CurrentUser.CreateSubKey($@"{classesSubKey}\NovaHTML\shell\open\command", writable: true))
            {
                progCmd.SetValue(null, "\"C:\\Browsers\\Nova\\novabrowser.exe\" --single-argument %1");
            }

            using RegistryKey classesRoot = Registry.CurrentUser.OpenSubKey(classesSubKey)!;

            var scanner = new InstalledBrowserScanner(
                hklmRoot: Registry.CurrentUser,
                hkcuRoot: Registry.CurrentUser,
                classesRoot: classesRoot,
                startMenuInternetSubKey: startMenuKey,
                registeredAppsSubKey: regAppsKey);

            BrowserDiscoveryResult result = scanner.Discover();

            IReadOnlySet<string> monitored = result.AllMonitoredProcessNames;

            Assert.Contains("floorpcustom", result.DynamicallyDiscoveredBrowsers);
            Assert.Contains("novabrowser", result.DynamicallyDiscoveredBrowsers);
            Assert.Contains("floorpcustom", monitored);
            Assert.Contains("novabrowser", monitored);

            // Built-in comprehensive set includes niche Chromium & Gecko browsers
            Assert.Contains("arc", monitored);
            Assert.Contains("opera_gx", monitored);
            Assert.Contains("floorp", monitored);
            Assert.Contains("thorium", monitored);
            Assert.Contains("comet", monitored);
            Assert.Contains("dia", monitored);
            Assert.Contains("duckduckgo", monitored);

            // Verify BrowserUrlGuard protects the newly discovered custom browser immediately after UpdateMonitoredBrowsers!
            var matcher = new DomainSuffixMatcher();
            matcher.UpdatePermanentDomains(["blocked-forever.com"]);
            var inspector = new FakeBrowserInspector
            {
                CurrentForeground = new ForegroundWindowInfo(new IntPtr(777), 9999, "novabrowser"),
                CurrentUrl = "https://blocked-forever.com/video"
            };
            var closer = new FakeTabCloser();

            using var guard = new BrowserUrlGuard(matcher, inspector, closer);
            Assert.Equal(BrowserGuardTickOutcome.NotABrowser, guard.EvaluateOnce()); // Not known before discovery

            guard.UpdateMonitoredBrowsers(result.AllMonitoredProcessNames);
            Assert.Equal(BrowserGuardTickOutcome.BlockedAndTabClosed, guard.EvaluateOnce());
            Assert.Single(closer.ClosedWindowHandles, new IntPtr(777));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData("urlbar-input", "Search with Google or enter address", "", true)]
    [InlineData("omnibox_view", "Address and search bar", "", true)]
    [InlineData("location_bar", "", "", true)]
    [InlineData("customEdit1", "Search or enter web address", "", true)]
    [InlineData("edit42", "", "https://example.com/page", true)]
    [InlineData("edit43", "", "reddit.com/r/dotnet", true)]
    [InlineData("pwdField", "Password", "secret123", false)]
    [InlineData("commentBox", "Add a comment", "hello world", false)]
    public void WindowsUiAutomationBrowserInspector_GenericAddressBarHeuristic_MatchesChromiumGeckoAndNicheBrowsers(
        string? automationId,
        string? name,
        string? currentValue,
        bool expectedMatch)
    {
        bool actual = WindowsUiAutomationBrowserInspector.IsLikelyAddressBarCandidate(automationId, name, currentValue);
        Assert.Equal(expectedMatch, actual);
    }
}
