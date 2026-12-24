using Enkrateia.Core.Blocking;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Xunit;

namespace Enkrateia.Tests;

public sealed class TorShieldAndDailySkipV34Tests
{
    [Theory]
    [InlineData("tor.exe", null, null, true)]
    [InlineData("tor", null, null, true)]
    [InlineData("obfs4proxy.exe", null, null, true)]
    [InlineData("snowflake-client.exe", null, null, true)]
    [InlineData("torbrowser.exe", null, null, true)]
    [InlineData("firefox.exe", @"C:\Users\Test\Desktop\Tor Browser\Browser\firefox.exe", null, true)]
    [InlineData("firefox.real", "/home/user/tor-browser/Browser/firefox.real", null, true)]
    [InlineData("firefox", "/usr/bin/firefox", "/home/user/tor-browser/Browser/firefox.real --profile /home/user/tor-browser/Browser/TorBrowser/Data/Browser/profile.default", true)]
    // Normal Firefox & VPNs MUST NEVER be blocked!
    [InlineData("firefox.exe", @"C:\Program Files\Mozilla Firefox\firefox.exe", null, false)]
    [InlineData("firefox", "/usr/lib/firefox/firefox", "/usr/lib/firefox/firefox", false)]
    [InlineData("wireguard.exe", @"C:\Program Files\WireGuard\wireguard.exe", null, false)]
    [InlineData("openvpn.exe", @"C:\Program Files\OpenVPN\bin\openvpn.exe", null, false)]
    [InlineData("ProtonVPN.exe", @"C:\Program Files\Proton\VPN\ProtonVPN.exe", null, false)]
    [InlineData("mullvad-vpn.exe", @"C:\Program Files\Mullvad VPN\mullvad-vpn.exe", null, false)]
    [InlineData("warp-svc.exe", @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-svc.exe", null, false)]
    [InlineData("tailscaled", "/usr/sbin/tailscaled", null, false)]
    [InlineData("monitor.exe", @"C:\Tools\monitor.exe", null, false)]
    [InlineData("editor.exe", @"C:\Tools\editor.exe", null, false)]
    public void TorBrowserDetector_BlocksTorOnly_LeavesFirefoxAndVpnsUntouched(
        string processName,
        string? exePath,
        string? cmdLine,
        bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, TorBrowserDetector.IsTorBrowserProcess(processName, exePath, cmdLine));
    }

    [Fact]
    public void WindowTitleFallback_CatchesBlockedDomains_AndHasZeroFalsePositives()
    {
        var matcher = new DomainSuffixMatcher();
        matcher.UpdatePermanentDomains(["badsite.com", "forbidden-media.org"]);
        matcher.UpdateAllowlistDomains(["github.com", "google.com"]);
        matcher.UpdateSessionDomains(["reddit.com"], isSessionBlockingActive: false);

        // Matches explicit blocked domain in portable/UIA-disabled browser title
        Assert.Equal(
            DomainBlockReason.Permanent24x7Blocklist,
            matcher.MatchWindowTitle("badsite.com - Watch Free — Tor Browser", out string hit1));
        Assert.Equal("badsite.com", hit1);

        Assert.Equal(
            DomainBlockReason.Permanent24x7Blocklist,
            matcher.MatchWindowTitle("https://sub.forbidden-media.org/watch/123 - Chromium", out string hit2));
        Assert.Equal("sub.forbidden-media.org", hit2);

        // Zero false positives on normal pages, code files, and allowlisted domains
        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchWindowTitle("Visual Studio Code - Program.cs", out _));
        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchWindowTitle("github.com/Sarcastic-0/Enkrateia - Google Chrome", out _));
        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchWindowTitle("Calculus Lecture 4.pdf - Mozilla Firefox", out _));
        Assert.Equal(DomainBlockReason.NotBlocked, matcher.MatchWindowTitle("reddit.com - Home - Brave", out _));

        // Session blocklist activates only when session blocking is active
        matcher.SetSessionBlockingActive(true);
        Assert.Equal(DomainBlockReason.SessionFocusBlocklist, matcher.MatchWindowTitle("reddit.com - Home - Brave", out string hit3));
        Assert.Equal("reddit.com", hit3);
    }

    [Fact]
    public void DailySkipQuota_EnforcesMaxOnePerDay_Max60Min_AndNoConsecutiveSkips()
    {
        var tracker = new DailySkipQuotaTracker();
        DateTimeOffset day1Utc = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        DateOnly day1 = new(2026, 12, 24);
        long mono0 = 1_000_000;

        // Initially 1/1 available
        DailySkipQuotaStatus init = tracker.Evaluate(day1Utc, day1, mono0);
        Assert.True(init.CanSkipToday);
        Assert.Equal(0, init.SkipsUsedToday);
        Assert.Equal(60, init.MaxSkipMinutes);

        // Requesting 90m clamps strictly to 60m and consumes daily quota
        DailySkipConsumeResult first = tracker.TryConsumeSkip(90, day1Utc, day1, mono0);
        Assert.True(first.Allowed);
        Assert.Equal(60, first.ClampedMinutes);
        Assert.False(first.QuotaStatus.CanSkipToday);
        Assert.True(first.QuotaStatus.RequiresCompletedFocusSession);

        // Second skip on same day is blocked
        DailySkipConsumeResult secondSameDay = tracker.TryConsumeSkip(30, day1Utc.AddHours(2), day1, mono0 + (long)TimeSpan.FromHours(2).TotalMilliseconds);
        Assert.False(secondSameDay.Allowed);

        // Next day WITHOUT completing a Study/Work session is STILL blocked (No Consecutive Skips!)
        DateTimeOffset day2Utc = day1Utc.AddHours(24);
        DateOnly day2 = new(2026, 12, 25);
        long monoDay2 = mono0 + (long)TimeSpan.FromHours(24).TotalMilliseconds;
        Assert.False(tracker.Evaluate(day2Utc, day2, monoDay2).CanSkipToday);

        // Completing a Timed Gaming session does NOT unlock consecutive skips
        Assert.False(tracker.RecordCompletedSession(SessionMode.Gaming));
        Assert.False(tracker.Evaluate(day2Utc, day2, monoDay2).CanSkipToday);

        // Completing a real Study (or Work) session unlocks next-day reset!
        Assert.True(tracker.RecordCompletedSession(SessionMode.Study));
        // Still blocked on day 1 (same day)
        Assert.False(tracker.Evaluate(day1Utc.AddHours(4), day1, mono0 + (long)TimeSpan.FromHours(4).TotalMilliseconds).CanSkipToday);
        // Unlocked on day 2 once real monotonic time has elapsed!
        Assert.True(tracker.Evaluate(day2Utc, day2, monoDay2).CanSkipToday);
    }

    [Fact]
    public void DailySkipQuota_RejectsForwardSystemClockTampering_AndPersistsAcrossRestart()
    {
        var tracker = new DailySkipQuotaTracker();
        DateTimeOffset day1Utc = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        DateOnly day1 = new(2026, 12, 24);
        long mono0 = 5_000_000;

        Assert.True(tracker.TryConsumeSkip(30, day1Utc, day1, mono0).Allowed);
        Assert.True(tracker.RecordCompletedSession(SessionMode.Work));

        // Attacker jumps Windows/Linux clock forward 24 hours, while monotonic uptime only moved 2 minutes!
        DateTimeOffset fakeDay2Utc = day1Utc.AddHours(24);
        DateOnly fakeDay2 = new(2026, 12, 25);
        long monoOnly2MinLater = mono0 + (long)TimeSpan.FromMinutes(2).TotalMilliseconds;

        DailySkipQuotaStatus tampered = tracker.Evaluate(fakeDay2Utc, fakeDay2, monoOnly2MinLater);
        Assert.False(tampered.CanSkipToday);
        Assert.Contains("clock jump", tampered.BlockedReason ?? "", StringComparison.OrdinalIgnoreCase);

        // Export & re-import sealed state -> quota stays enforced across process restarts
        string sealedState = tracker.ExportSealedState();
        var reloaded = new DailySkipQuotaTracker();
        reloaded.ImportSealedState(sealedState);
        Assert.False(reloaded.Evaluate(day1Utc.AddHours(1), day1, mono0 + 3_600_000).CanSkipToday);
    }
}
