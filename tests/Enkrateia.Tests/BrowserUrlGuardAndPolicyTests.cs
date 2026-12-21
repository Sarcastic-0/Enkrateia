using Enkrateia.Core.DomainParsing;
using Enkrateia.Platform.Windows.Network;
using Enkrateia.UI.Guard;
using Microsoft.Win32;
using Xunit;

namespace Enkrateia.Tests;

internal sealed class FakeBrowserInspector : IForegroundBrowserInspector
{
    public ForegroundWindowInfo? CurrentForeground { get; set; }
    public string? CurrentUrl { get; set; }
    public int ReadUrlCallCount { get; private set; }

    public ForegroundWindowInfo? GetForegroundWindowInfo() => CurrentForeground;

    public string? TryReadAddressBarUrl(IntPtr browserHwnd, string browserProcessName)
    {
        ReadUrlCallCount++;
        return CurrentUrl;
    }
}

internal sealed class FakeTabCloser : IBrowserTabCloser
{
    public bool FocusStillMatches { get; set; } = true;
    public List<IntPtr> ClosedWindowHandles { get; } = [];

    public bool TryCloseActiveTabIfStillForeground(IntPtr expectedBrowserHwnd)
    {
        if (!FocusStillMatches)
        {
            return false;
        }
        ClosedWindowHandles.Add(expectedBrowserHwnd);
        return true;
    }
}

public sealed class BrowserUrlGuardAndPolicyTests
{
    [Theory]
    [InlineData("https://www.Example.COM/watch?v=123", true, "www.example.com")]
    [InlineData("reddit.com/r/programming", true, "reddit.com")]
    [InlineData("view-source:https://sub.blocked.org:8443/index.html", true, "sub.blocked.org")]
    [InlineData("http://user:pass@cdn.site.co.uk/path", true, "cdn.site.co.uk")]
    [InlineData("chrome://settings/security", false, "")]
    [InlineData("edge://flags", false, "")]
    [InlineData("about:blank", false, "")]
    [InlineData("file:///C:/Users/Study/notes.pdf", false, "")]
    [InlineData("how to study linear algebra", false, "")]
    public void DomainSuffixMatcher_ExtractsAndNormalizesBrowserAddressBarUrls(
        string rawInput,
        bool expectedValid,
        string expectedHost)
    {
        bool parsed = DomainSuffixMatcher.TryExtractHostFromAddressBar(rawInput, out string host);
        Assert.Equal(expectedValid, parsed);
        if (expectedValid)
        {
            Assert.Equal(expectedHost, host);
        }
    }

    [Fact]
    public async Task DomainSuffixMatcher_MatchesReal195kPermanentFrozenSet_WithSubdomainSuffixSupport()
    {
        string repoPermanentDir = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "blocklists", "permanent"));
        var parser = new PermanentDomainListParser();
        DomainParseResult parsed = await parser.ParseDirectoryAsync(repoPermanentDir);

        Assert.True(parsed.Domains.Count > 150_000);

        var matcher = new DomainSuffixMatcher();
        matcher.UpdatePermanentDomains(parsed.Domains);
        matcher.UpdateSessionDomains(["youtube.com", "www.youtube.com"], isSessionBlockingActive: false);

        string samplePermanent = parsed.Domains[parsed.Domains.Count / 3];

        // Exact & deep subdomain match against 195k+ FrozenSet works 24/7 even when session blocking is off!
        Assert.Equal(
            DomainBlockReason.Permanent24x7Blocklist,
            matcher.MatchAddressBarUrl($"https://video.cdn.{samplePermanent}/stream", out string matchedSub));
        Assert.Equal($"video.cdn.{samplePermanent}", matchedSub);

        // Session domain is NOT blocked in IDLE / DOPAMINE_BREAK
        Assert.Equal(
            DomainBlockReason.NotBlocked,
            matcher.MatchAddressBarUrl("https://m.youtube.com/watch?v=abc", out _));

        // Session domain IS blocked once STUDY_LOCKED activates
        matcher.SetSessionBlockingActive(true);
        Assert.Equal(
            DomainBlockReason.SessionFocusBlocklist,
            matcher.MatchAddressBarUrl("https://m.youtube.com/watch?v=abc", out string matchedYt));
        Assert.Equal("m.youtube.com", matchedYt);

        // Unrelated study domain remains allowed
        Assert.Equal(
            DomainBlockReason.NotBlocked,
            matcher.MatchAddressBarUrl("https://learn.microsoft.com/en-us/dotnet/", out _));
    }

    [Fact]
    public void BrowserUrlGuard_SkipsNonBrowsers_CachesUnchangedTabs_AndClosesBlockedTabsAcrossVpn()
    {
        var matcher = new DomainSuffixMatcher();
        matcher.UpdatePermanentDomains(["blocked-forever.com", "www.blocked-forever.com"]);
        matcher.UpdateSessionDomains(["youtube.com", "www.youtube.com"], isSessionBlockingActive: false);

        var inspector = new FakeBrowserInspector();
        var closer = new FakeTabCloser();
        var notifications = new List<(string Host, DomainBlockReason Reason)>();

        using var guard = new BrowserUrlGuard(
            matcher,
            inspector,
            closer,
            onBlockedCallback: (host, reason) => notifications.Add((host, reason)));

        // 1. Non-browser window (VS Code) -> near-zero CPU, never queries UI Automation!
        inspector.CurrentForeground = new ForegroundWindowInfo(new IntPtr(100), 1111, "Code");
        inspector.CurrentUrl = "https://blocked-forever.com";
        Assert.Equal(BrowserGuardTickOutcome.NotABrowser, guard.EvaluateOnce());
        Assert.Equal(0, inspector.ReadUrlCallCount);

        // 2. Allowed URL in Brave -> Allowed on first tick, CachedUnchanged on second tick!
        IntPtr braveHwnd = new(200);
        inspector.CurrentForeground = new ForegroundWindowInfo(braveHwnd, 2222, "brave");
        inspector.CurrentUrl = "https://learn.microsoft.com/dotnet";
        Assert.Equal(BrowserGuardTickOutcome.Allowed, guard.EvaluateOnce());
        Assert.Equal(BrowserGuardTickOutcome.CachedUnchanged, guard.EvaluateOnce());
        Assert.Empty(closer.ClosedWindowHandles);

        // 3. Permanent 24/7 blocked subdomain in Firefox (even in IDLE / Dopamine Break + VPN active) -> closes tab!
        IntPtr firefoxHwnd = new(300);
        inspector.CurrentForeground = new ForegroundWindowInfo(firefoxHwnd, 3333, "firefox");
        inspector.CurrentUrl = "media.blocked-forever.com/clip";
        Assert.Equal(BrowserGuardTickOutcome.BlockedAndTabClosed, guard.EvaluateOnce());
        Assert.Single(closer.ClosedWindowHandles, firefoxHwnd);
        Assert.Single(notifications, n => n.Host == "media.blocked-forever.com" && n.Reason == DomainBlockReason.Permanent24x7Blocklist);

        // 4. Focus race guard: if user switched windows right before Ctrl+W, do NOT send Ctrl+W!
        closer.FocusStillMatches = false;
        Assert.Equal(BrowserGuardTickOutcome.BlockedButFocusChangedBeforeClose, guard.EvaluateOnce());
        Assert.Single(closer.ClosedWindowHandles);

        // 5. Session domain (youtube.com) allowed in IDLE, then immediately closed when STUDY_LOCKED activates!
        closer.FocusStillMatches = true;
        inspector.CurrentUrl = "https://www.youtube.com/watch?v=999";
        Assert.Equal(BrowserGuardTickOutcome.Allowed, guard.EvaluateOnce());

        matcher.SetSessionBlockingActive(true);
        Assert.Equal(BrowserGuardTickOutcome.BlockedAndTabClosed, guard.EvaluateOnce());
        Assert.Equal(2, closer.ClosedWindowHandles.Count);
        Assert.Contains(notifications, n => n.Host == "www.youtube.com" && n.Reason == DomainBlockReason.SessionFocusBlocklist);
    }

    [Fact]
    public async Task FirewallAndDohManager_AppliesCappedUrlBlocklist_NeverBlocksVpns_AndCleansUp()
    {
        string testSubKey = @"Software\EnkrateiaTests_BrowserPolicy_" + Guid.NewGuid().ToString("N");
        try
        {
            var manager = new FirewallAndDohManager(
                rootHive: Registry.CurrentUser,
                chromiumPolicySubKeys: [testSubKey]);

            // Feed 300 session domains (with www duplicates) -> must cap at 250 and NEVER write VPN-blocking keys!
            string[] manySessionDomains = Enumerable.Range(1, 300)
                .SelectMany(i => new[] { $"distraction-{i:D3}.com", $"www.distraction-{i:D3}.com" })
                .ToArray();

            manager.ApplyPermanentDohPolicy();
            manager.ApplySessionUrlBlocklist(manySessionDomains);
            await manager.ApplySessionHardeningAsync([]);

            using (RegistryKey policyKey = Registry.CurrentUser.OpenSubKey(testSubKey)!)
            {
                Assert.Equal("off", policyKey.GetValue("DnsOverHttpsMode"));
                Assert.Null(policyKey.GetValue("ProxyMode"));
                Assert.Null(policyKey.GetValue("TorDisabled"));
                Assert.Null(policyKey.OpenSubKey("ExtensionInstallBlocklist"));

                using RegistryKey urlListKey = policyKey.OpenSubKey("URLBlocklist")!;
                Assert.Equal(FirewallAndDohManager.MaxRegistryUrlBlocklistEntries, urlListKey.ValueCount);
            }

            // Clean recovery removes session URLBlocklist while keeping 24/7 permanent DoH policy active (and never blocking VPNs)
            await manager.ClearSessionHardeningAsync();

            using (RegistryKey policyKey = Registry.CurrentUser.OpenSubKey(testSubKey)!)
            {
                Assert.Null(policyKey.OpenSubKey("URLBlocklist"));
                Assert.Equal("off", policyKey.GetValue("DnsOverHttpsMode"));
                Assert.Null(policyKey.GetValue("ProxyMode"));
                Assert.Null(policyKey.GetValue("TorDisabled"));
                Assert.Null(policyKey.OpenSubKey("ExtensionInstallBlocklist"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }
}
