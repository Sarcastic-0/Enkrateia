using System.Collections.Frozen;
using System.Globalization;
using Enkrateia.Core.Models;

namespace Enkrateia.Core.DomainParsing;

public enum DomainBlockReason
{
    NotBlocked = 0,
    Permanent24x7Blocklist = 1,
    SessionFocusBlocklist = 2
}

/// <summary>
/// Thread-safe, zero-lock FrozenSet domain matcher supporting exact and parent-domain suffix matching
/// for 200,000+ permanent domains plus active study-session domains, along with browser address-bar URL extraction.
/// </summary>
public sealed class DomainSuffixMatcher
{
    private static readonly IdnMapping Idn = new();

    private static readonly string[] IgnoredInternalSchemes =
    [
        "chrome://",
        "chrome-extension://",
        "edge://",
        "brave://",
        "opera://",
        "vivaldi://",
        "about:",
        "moz-extension://",
        "file://",
        "data:",
        "javascript:",
        "blob:"
    ];

    private volatile FrozenSet<string> _allowlistDomains = FrozenSet<string>.Empty;
    private volatile FrozenSet<string> _permanentDomains = FrozenSet<string>.Empty;
    private volatile FrozenSet<string> _sessionDomains = FrozenSet<string>.Empty;
    private volatile bool _sessionBlockingActive;
    private long _revision;

    public int AllowlistCount => _allowlistDomains.Count;
    public int PermanentCount => _permanentDomains.Count;
    public int SessionCount => _sessionDomains.Count;
    public bool IsSessionBlockingActive => _sessionBlockingActive;
    public long Revision => Volatile.Read(ref _revision);

    public void UpdateAllowlistDomains(IEnumerable<string> normalizedDomains)
    {
        ArgumentNullException.ThrowIfNull(normalizedDomains);
        _allowlistDomains = normalizedDomains.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        Interlocked.Increment(ref _revision);
    }

    public void UpdatePermanentDomains(IEnumerable<string> normalizedDomains)
    {
        ArgumentNullException.ThrowIfNull(normalizedDomains);
        _permanentDomains = normalizedDomains.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        Interlocked.Increment(ref _revision);
    }

    public void UpdateSessionDomains(IEnumerable<string> normalizedDomains, bool isSessionBlockingActive)
    {
        ArgumentNullException.ThrowIfNull(normalizedDomains);
        _sessionDomains = normalizedDomains.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _sessionBlockingActive = isSessionBlockingActive;
        Interlocked.Increment(ref _revision);
    }

    public void SetSessionBlockingActive(bool isActive)
    {
        if (_sessionBlockingActive != isActive)
        {
            _sessionBlockingActive = isActive;
            Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>
    /// Extracts a normalized lowercase hostname from a browser address bar string (which may omit https://,
    /// include view-source:, ports, paths, or query strings). Returns false for internal browser pages or search phrases.
    /// </summary>
    public static bool TryExtractHostFromAddressBar(string? rawAddressBarText, out string normalizedHost)
    {
        normalizedHost = string.Empty;
        if (string.IsNullOrWhiteSpace(rawAddressBarText))
        {
            return false;
        }

        ReadOnlySpan<char> span = rawAddressBarText.AsSpan().Trim();

        // Reject plain search queries typed into the omnibox (e.g., "how to study calculus")
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsWhiteSpace(span[i]))
            {
                return false;
            }
        }

        // Unwrap 'view-source:' prefix so users cannot bypass by viewing source of a blocked domain
        if (span.StartsWith("view-source:".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            span = span["view-source:".Length..];
        }

        // Skip internal browser pages (chrome://settings, edge://, about:blank, file://, etc.)
        foreach (string ignored in IgnoredInternalSchemes)
        {
            if (span.StartsWith(ignored.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Strip scheme (http://, https://, etc.)
        int schemeIdx = span.IndexOf("://".AsSpan(), StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            span = span[(schemeIdx + 3)..];
        }

        // Strip path, query, or fragment
        int delimiterIdx = span.IndexOfAny("/?#\\".AsSpan());
        if (delimiterIdx >= 0)
        {
            span = span[..delimiterIdx];
        }

        // Strip optional credentials (user:pass@host)
        int atIdx = span.LastIndexOf('@');
        if (atIdx >= 0)
        {
            span = span[(atIdx + 1)..];
        }

        // Strip explicit port (:443, :8080)
        int colonIdx = span.IndexOf(':');
        if (colonIdx >= 0)
        {
            if (span[0] == '[')
            {
                return false;
            }
            span = span[..colonIdx];
        }

        span = span.Trim('.');
        if (span.IsEmpty || span.Length > 253)
        {
            return false;
        }

        bool hasNonAscii = false;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] > 127)
            {
                hasNonAscii = true;
                break;
            }
        }

        string candidate;
        if (hasNonAscii)
        {
            try
            {
                candidate = Idn.GetAscii(span.ToString()).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        else
        {
            candidate = span.ToString().ToLowerInvariant();
        }

        if (!PermanentDomainListParser.IsValidDomainHostname(candidate.AsSpan()))
        {
            return false;
        }

        normalizedHost = candidate;
        return true;
    }

    /// <summary>
    /// Checks a normalized hostname against the Permanent 24/7 FrozenSet (always active) and,
    /// when Study Locked, the Session FrozenSet, using exact + parent-domain suffix matching.
    /// </summary>
    public DomainBlockReason MatchHost(string normalizedHost)
    {
        if (string.IsNullOrWhiteSpace(normalizedHost))
        {
            return DomainBlockReason.NotBlocked;
        }

        FrozenSet<string> allowlist = _allowlistDomains;
        FrozenSet<string> permanent = _permanentDomains;
        FrozenSet<string> session = _sessionDomains;
        bool checkSession = _sessionBlockingActive && session.Count > 0;
        bool isAllowlisted = IsInDomainSetOrParent(normalizedHost, allowlist);

        string current = normalizedHost.TrimEnd('.');
        while (true)
        {
            // Explicit session social-media blocks (when STUDY_LOCKED) still apply unless allowlisted
            if (checkSession && session.Contains(current))
            {
                return DomainBlockReason.SessionFocusBlocklist;
            }

            // Essential allowlist ALWAYS takes precedence over permanent blocklists (e.g., StevenBlack)
            if (!isAllowlisted && permanent.Contains(current))
            {
                return DomainBlockReason.Permanent24x7Blocklist;
            }

            int dot = current.IndexOf('.');
            if (dot < 0)
            {
                break;
            }

            string parent = current[(dot + 1)..];
            // Never match a bare TLD like 'com' or 'org'
            if (parent.IndexOf('.') < 0)
            {
                break;
            }

            current = parent;
        }

        return DomainBlockReason.NotBlocked;
    }

    public static bool IsInDomainSetOrParent(string normalizedHost, FrozenSet<string> domainSet)
    {
        if (domainSet.Count == 0 || string.IsNullOrWhiteSpace(normalizedHost))
        {
            return false;
        }

        string current = normalizedHost.TrimEnd('.');
        while (true)
        {
            if (domainSet.Contains(current))
            {
                return true;
            }

            int dot = current.IndexOf('.');
            if (dot < 0)
            {
                break;
            }

            string parent = current[(dot + 1)..];
            if (parent.IndexOf('.') < 0)
            {
                break;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>
    /// Convenience method: extracts host from a browser address bar URL and evaluates block status.
    /// </summary>
    public DomainBlockReason MatchAddressBarUrl(string? rawAddressBarUrl, out string matchedHost)
    {
        if (!TryExtractHostFromAddressBar(rawAddressBarUrl, out matchedHost))
        {
            return DomainBlockReason.NotBlocked;
        }

        return MatchHost(matchedHost);
    }

    /// <summary>
    /// Performs an O(1) instant diagnostic lookup for any raw URL or domain against the active
    /// Allowlist, Session Focus Blocklist, and 24/7 Permanent Blocklist, returning the exact matched rule.
    /// </summary>
    public DomainLookupResult LookupUrl(string? rawUrlOrDomain)
    {
        if (!TryExtractHostFromAddressBar(rawUrlOrDomain, out string normalized))
        {
            return new DomainLookupResult(
                IsValidInput: false,
                NormalizedDomain: string.Empty,
                IsBlocked: false,
                IsAllowlisted: false,
                MatchedRule: null,
                Source: "Invalid",
                Message: "Enter a valid domain or URL (e.g., example.com or https://example.com/path).");
        }

        FrozenSet<string> allowlist = _allowlistDomains;
        FrozenSet<string> permanent = _permanentDomains;
        FrozenSet<string> session = _sessionDomains;
        bool checkSession = _sessionBlockingActive && session.Count > 0;

        string? matchedAllowlist = FindMatchedDomainOrParent(normalized, allowlist);
        if (matchedAllowlist is not null)
        {
            return new DomainLookupResult(
                IsValidInput: true,
                NormalizedDomain: normalized,
                IsBlocked: false,
                IsAllowlisted: true,
                MatchedRule: matchedAllowlist,
                Source: "Allowlist",
                Message: $"Allowlisted — Not Blocked (matched allowlist rule: {matchedAllowlist})");
        }

        if (checkSession)
        {
            string? matchedSession = FindMatchedDomainOrParent(normalized, session);
            if (matchedSession is not null)
            {
                return new DomainLookupResult(
                    IsValidInput: true,
                    NormalizedDomain: normalized,
                    IsBlocked: true,
                    IsAllowlisted: false,
                    MatchedRule: matchedSession,
                    Source: "Session",
                    Message: $"Blocked (Active Session) — matched rule: {matchedSession}");
            }
        }

        string? matchedPermanent = FindMatchedDomainOrParent(normalized, permanent);
        if (matchedPermanent is not null)
        {
            return new DomainLookupResult(
                IsValidInput: true,
                NormalizedDomain: normalized,
                IsBlocked: true,
                IsAllowlisted: false,
                MatchedRule: matchedPermanent,
                Source: "Permanent24x7",
                Message: $"Blocked (Found in 24/7 Permanent Blocklist) — matched rule: {matchedPermanent}");
        }

        return new DomainLookupResult(
            IsValidInput: true,
            NormalizedDomain: normalized,
            IsBlocked: false,
            IsAllowlisted: false,
            MatchedRule: null,
            Source: "NotFound",
            Message: $"Not Found — {normalized} is not blocked by Enkrateia.");
    }

    private static readonly char[] WindowTitleTokenDelimiters =
    [
        ' ', '\t', '\r', '\n', '|', '—', '–', '·', '•', '(', ')', '[', ']', '{', '}', '<', '>', '"', '\'', ',', ';', '!'
    ];

    private static readonly string[] KnownBrowserTitleSuffixes =
    [
        " - Google Chrome",
        " — Mozilla Firefox",
        " - Mozilla Firefox",
        " - Microsoft​ Edge",
        " - Microsoft Edge",
        " - Brave",
        " - Opera",
        " - Vivaldi",
        " — LibreWolf",
        " - LibreWolf",
        " — Waterfox",
        " — Floorp",
        " — Zen Browser",
        " — Tor Browser",
        " - Tor Browser",
        " — Mullvad Browser",
        " - Chromium",
        " - Ungoogled Chromium",
        " - Thorium",
        " - Pale Moon",
        " - DuckDuckGo"
    ];

    public static bool IsLikelyBrowserWindowTitle(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return false;
        }

        foreach (string suffix in KnownBrowserTitleSuffixes)
        {
            if (windowTitle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                windowTitle.Contains(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Strict token/domain-boundary fallback for portable browsers or browsers with UI Automation disabled.
    /// Extracts explicit domain/URL tokens from a window title and matches them against the allowlist,
    /// 24/7 permanent blocklist, and active session blocklist with zero false positives on normal prose.
    /// </summary>
    public DomainBlockReason MatchWindowTitle(string? windowTitle, out string matchedHost)
    {
        matchedHost = string.Empty;
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return DomainBlockReason.NotBlocked;
        }

        string[] tokens = windowTitle.Split(WindowTitleTokenDelimiters, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim('-', ':', '.', '/', '\\');
            if (token.Length < 4 || !token.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryExtractHostFromAddressBar(token, out string host))
            {
                continue;
            }

            DomainBlockReason reason = MatchHost(host);
            if (reason != DomainBlockReason.NotBlocked)
            {
                matchedHost = host;
                return reason;
            }
        }

        return DomainBlockReason.NotBlocked;
    }

    private static string? FindMatchedDomainOrParent(string normalizedHost, FrozenSet<string> domainSet)
    {
        if (domainSet.Count == 0 || string.IsNullOrWhiteSpace(normalizedHost))
        {
            return null;
        }

        string current = normalizedHost.TrimEnd('.');
        while (true)
        {
            if (domainSet.Contains(current))
            {
                return current;
            }

            int dot = current.IndexOf('.');
            if (dot < 0)
            {
                break;
            }

            string parent = current[(dot + 1)..];
            if (parent.IndexOf('.') < 0)
            {
                break;
            }

            current = parent;
        }

        return null;
    }
}
