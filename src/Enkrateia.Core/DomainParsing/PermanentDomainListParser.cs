using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Enkrateia.Core.DomainParsing;

/// <summary>
/// Immutable result of scanning and normalizing domain list files from blocklists/permanent/.
/// </summary>
public sealed record DomainParseResult(
    IReadOnlyList<string> Domains,
    int ScannedFileCount,
    int RawLinesProcessed,
    int RejectedEntryCount,
    string ContentSha256Hex,
    bool ExceedsRecommendedHostsThreshold,
    string? AdvisoryMessage);

/// <summary>
/// High-throughput, streaming domain list parser for blocklists/permanent/ (.txt, .csv, .list).
/// Normalizes plain domains, hosts-formatted lines, URLs, and CSV columns; strips comments;
/// excludes loopback/reserved hostnames; deduplicates; and automatically covers both apex and www variants.
/// </summary>
public sealed class PermanentDomainListParser
{
    public const int RecommendedHostsDomainThreshold = 50_000;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt",
        ".csv",
        ".list"
    };

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README.txt",
        "README.md",
        "LICENSE.txt"
    };

    private static readonly HashSet<string> ReservedHostnames = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "localhost.localdomain",
        "local",
        "broadcasthost",
        "ip6-localhost",
        "ip6-loopback",
        "ip6-localnet",
        "ip6-mcastprefix",
        "ip6-allnodes",
        "ip6-allrouters",
        "ip6-allhosts",
        "wpad",
        "0.0.0.0",
        "127.0.0.1",
        "255.255.255.255"
    };

    /// <summary>
    /// Common two-level country-code public suffixes so e.g. example.co.uk also auto-expands to www.example.co.uk.
    /// </summary>
    private static readonly HashSet<string> CommonCompoundPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "com.au", "net.au", "org.au",
        "co.jp", "ne.jp", "or.jp",
        "com.br", "org.br",
        "co.nz", "org.nz",
        "co.za", "co.in", "com.mx", "com.tr", "com.sg", "com.hk", "co.kr"
    };

    private static readonly IdnMapping Idn = new();

    /// <summary>
    /// Scans all .txt, .csv, and .list files inside <paramref name="directoryPath"/> (and any nested subfolders)
    /// and returns a sorted, deduplicated, normalized domain set.
    /// </summary>
    public async Task<DomainParseResult> ParseDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return new DomainParseResult(
                Domains: Array.Empty<string>(),
                ScannedFileCount: 0,
                RawLinesProcessed: 0,
                RejectedEntryCount: 0,
                ContentSha256Hex: ComputeSortedDomainsSha256(Array.Empty<string>()),
                ExceedsRecommendedHostsThreshold: false,
                AdvisoryMessage: null);
        }

        string[] candidateFiles = Directory
            .EnumerateFiles(directoryPath, "*.*", SearchOption.AllDirectories)
            .Where(path =>
                SupportedExtensions.Contains(Path.GetExtension(path)) &&
                !IgnoredFileNames.Contains(Path.GetFileName(path)))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var uniqueDomains = new HashSet<string>(StringComparer.Ordinal);
        int rawLinesProcessed = 0;
        int rejectedCount = 0;

        foreach (string filePath in candidateFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isCsv = string.Equals(Path.GetExtension(filePath), ".csv", StringComparison.OrdinalIgnoreCase);

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                useAsync: true);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                rawLinesProcessed++;
                ParseLineIntoSet(line.AsSpan(), isCsv, uniqueDomains, ref rejectedCount);
            }
        }

        return FinalizeResult(uniqueDomains, candidateFiles.Length, rawLinesProcessed, rejectedCount);
    }

    /// <summary>
    /// Parses arbitrary lines in-memory (useful for unit tests and Tier 3 manual domain bulk imports).
    /// </summary>
    public DomainParseResult ParseLines(IEnumerable<string> lines, bool isCsv = false)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var uniqueDomains = new HashSet<string>(StringComparer.Ordinal);
        int rawLinesProcessed = 0;
        int rejectedCount = 0;

        foreach (string line in lines)
        {
            rawLinesProcessed++;
            if (line is not null)
            {
                ParseLineIntoSet(line.AsSpan(), isCsv, uniqueDomains, ref rejectedCount);
            }
        }

        return FinalizeResult(uniqueDomains, scannedFileCount: 1, rawLinesProcessed, rejectedCount);
    }

    /// <summary>
    /// Validates and normalizes a single user-entered domain or URL, returning the normalized domain
    /// and its paired apex/www counterpart.
    /// </summary>
    public static IReadOnlyList<string> NormalizeAndExpandSingle(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return Array.Empty<string>();
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        int rejected = 0;
        ParseLineIntoSet(rawInput.AsSpan(), isCsv: false, set, ref rejected);
        return set.OrderBy(d => d, StringComparer.Ordinal).ToArray();
    }

    private static DomainParseResult FinalizeResult(
        HashSet<string> uniqueDomains,
        int scannedFileCount,
        int rawLinesProcessed,
        int rejectedCount)
    {
        string[] sorted = uniqueDomains.ToArray();
        Array.Sort(sorted, StringComparer.Ordinal);

        string sha256Hex = ComputeSortedDomainsSha256(sorted);
        bool exceedsThreshold = sorted.Length > RecommendedHostsDomainThreshold;
        string? advisory = exceedsThreshold
            ? $"Loaded {sorted.Length:N0} permanent domains (>{RecommendedHostsDomainThreshold:N0}). " +
              "Enkrateia packs 9 domains per 0.0.0.0 line for fast Windows Dnscache parsing; for even larger lists, " +
              "consider enabling the optional local DNS Sinkhole (127.0.0.1:53) behind INetworkBlocker."
            : null;

        return new DomainParseResult(
            Domains: sorted,
            ScannedFileCount: scannedFileCount,
            RawLinesProcessed: rawLinesProcessed,
            RejectedEntryCount: rejectedCount,
            ContentSha256Hex: sha256Hex,
            ExceedsRecommendedHostsThreshold: exceedsThreshold,
            AdvisoryMessage: advisory);
    }

    private static void ParseLineIntoSet(
        ReadOnlySpan<char> line,
        bool isCsv,
        HashSet<string> targetSet,
        ref int rejectedCount)
    {
        line = line.Trim();
        if (line.IsEmpty)
        {
            return;
        }

        // Full-line comments: '#' or '//' or '!' (AdBlock comment headers)
        if (line[0] == '#' || line[0] == '!' || line.StartsWith("//".AsSpan(), StringComparison.Ordinal))
        {
            return;
        }

        // Strip trailing '#' comment (only if not inside a URL fragment, or strip fragment/comment identically!)
        int hashIndex = line.IndexOf('#');
        if (hashIndex >= 0)
        {
            line = line[..hashIndex].Trim();
            if (line.IsEmpty)
            {
                return;
            }
        }

        // Strip inline '//' comment ONLY when preceded by whitespace so 'https://example.com' is preserved!
        int inlineSlashComment = FindWhitespacePrefixedDoubleSlash(line);
        if (inlineSlashComment >= 0)
        {
            line = line[..inlineSlashComment].Trim();
            if (line.IsEmpty)
            {
                return;
            }
        }

        if (isCsv && line.IndexOf(',') >= 0)
        {
            ParseCsvTokens(line, targetSet, ref rejectedCount);
            return;
        }

        // Handle hosts-formatted or whitespace/comma-separated tokens:
        // e.g., "0.0.0.0 example.com www.example.com" or "127.0.0.1 bad.org" or "example.com"
        ParseWhitespaceOrCommaTokens(line, targetSet, ref rejectedCount);
    }

    private static void ParseCsvTokens(
        ReadOnlySpan<char> line,
        HashSet<string> targetSet,
        ref int rejectedCount)
    {
        bool matchedAny = false;
        int start = 0;
        while (start <= line.Length)
        {
            int comma = line[start..].IndexOf(',');
            ReadOnlySpan<char> cell = comma >= 0
                ? line.Slice(start, comma)
                : line[start..];

            cell = cell.Trim().Trim('"').Trim('\'').Trim();
            if (!cell.IsEmpty && TryNormalizeTokenToDomain(cell, out string? domain) && domain is not null)
            {
                AddDomainWithApexAndWww(domain, targetSet);
                matchedAny = true;
            }

            if (comma < 0)
            {
                break;
            }
            start += comma + 1;
        }

        if (!matchedAny)
        {
            // Don't penalize common CSV header rows like "domain,category" as critical errors,
            // just count non-comment rejected lines for diagnostics.
            rejectedCount++;
        }
    }

    private static void ParseWhitespaceOrCommaTokens(
        ReadOnlySpan<char> line,
        HashSet<string> targetSet,
        ref int rejectedCount)
    {
        int index = 0;
        int tokenIndex = 0;
        bool addedAny = false;

        while (index < line.Length)
        {
            while (index < line.Length && (char.IsWhiteSpace(line[index]) || line[index] == ',' || line[index] == ';'))
            {
                index++;
            }

            if (index >= line.Length)
            {
                break;
            }

            int tokenStart = index;
            while (index < line.Length && !char.IsWhiteSpace(line[index]) && line[index] != ',' && line[index] != ';')
            {
                index++;
            }

            ReadOnlySpan<char> token = line[tokenStart..index].Trim('"').Trim('\'');
            if (token.IsEmpty)
            {
                continue;
            }

            // First token on a hosts line is commonly an IP address like 0.0.0.0, 127.0.0.1, ::1, ::
            if (tokenIndex == 0 && IsLeadingHostsIpLiteral(token))
            {
                tokenIndex++;
                continue;
            }

            tokenIndex++;

            if (TryNormalizeTokenToDomain(token, out string? normalized) && normalized is not null)
            {
                AddDomainWithApexAndWww(normalized, targetSet);
                addedAny = true;
            }
            else if (!IsReservedOrLoopbackToken(token))
            {
                rejectedCount++;
            }
        }

        if (!addedAny && tokenIndex == 0)
        {
            rejectedCount++;
        }
    }

    private static bool IsLeadingHostsIpLiteral(ReadOnlySpan<char> token)
    {
        if (token.Equals("0.0.0.0".AsSpan(), StringComparison.Ordinal) ||
            token.Equals("127.0.0.1".AsSpan(), StringComparison.Ordinal) ||
            token.Equals("::1".AsSpan(), StringComparison.Ordinal) ||
            token.Equals("::".AsSpan(), StringComparison.Ordinal) ||
            token.Equals("255.255.255.255".AsSpan(), StringComparison.Ordinal) ||
            token.Equals("fe80::1%lo0".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            token.Equals("ff00::0".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            token.Equals("ff02::1".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            token.Equals("ff02::2".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            token.Equals("ff02::3".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Only run IPAddress.TryParse when token looks like an IPv4/IPv6 literal (starts with digit or contains ':')
        // and avoid treating plain numeric labels improperly.
        if (token.IndexOf(':') >= 0)
        {
            return IPAddress.TryParse(token, out _);
        }

        bool allDigitsOrDots = true;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if ((c < '0' || c > '9') && c != '.')
            {
                allDigitsOrDots = false;
                break;
            }
        }

        return allDigitsOrDots && IPAddress.TryParse(token, out _);
    }

    private static bool IsReservedOrLoopbackToken(ReadOnlySpan<char> token)
    {
        if (token.Length > 64)
        {
            return false;
        }
        return ReservedHostnames.Contains(token.ToString());
    }

    private static bool TryNormalizeTokenToDomain(ReadOnlySpan<char> rawToken, out string? normalizedDomain)
    {
        normalizedDomain = null;
        ReadOnlySpan<char> span = rawToken.Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        // Support AdBlock-style "||example.com^" syntax gracefully if user drops an AdGuard/uBlock list!
        if (span.StartsWith("||".AsSpan(), StringComparison.Ordinal))
        {
            span = span[2..];
            int caretIdx = span.IndexOf('^');
            if (caretIdx >= 0)
            {
                span = span[..caretIdx];
            }
        }

        // Strip http:// or https:// (or any scheme://)
        int schemeSeparator = span.IndexOf("://".AsSpan(), StringComparison.Ordinal);
        if (schemeSeparator >= 0)
        {
            span = span[(schemeSeparator + 3)..];
        }

        // Strip path, query string, or caret delimiters
        int slashIdx = span.IndexOfAny('/', '?', '\\');
        if (slashIdx >= 0)
        {
            span = span[..slashIdx];
        }

        // Strip userinfo credentials (user:pass@host)
        int atIdx = span.LastIndexOf('@');
        if (atIdx >= 0)
        {
            span = span[(atIdx + 1)..];
        }

        // Strip explicit port (:80, :443, etc.)
        int colonIdx = span.IndexOf(':');
        if (colonIdx >= 0)
        {
            // Reject IPv6 bracketed hosts like [::1]
            if (span[0] == '[')
            {
                return false;
            }
            span = span[..colonIdx];
        }

        // Strip wildcard prefix "*.example.com" -> "example.com" and leading/trailing dots
        if (span.StartsWith("*.".AsSpan(), StringComparison.Ordinal))
        {
            span = span[2..];
        }
        span = span.Trim('.');

        if (span.IsEmpty || span.Length > 253)
        {
            return false;
        }

        // Fast-path ASCII lowercase conversion without extra allocations unless non-ASCII IDN is encountered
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
            candidate = string.Create(span.Length, span.ToString(), static (dst, src) =>
            {
                for (int i = 0; i < src.Length; i++)
                {
                    char c = src[i];
                    dst[i] = (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;
                }
            });
        }

        if (ReservedHostnames.Contains(candidate))
        {
            return false;
        }

        if (!IsValidDomainHostname(candidate.AsSpan()))
        {
            return false;
        }

        normalizedDomain = candidate;
        return true;
    }

    /// <summary>
    /// Strict RFC 1035 / RFC 1123 hostname validator:
    /// - Total length 3..253
    /// - At least two dot-separated labels (must include TLD)
    /// - Each label 1..63 chars, [a-z0-9-] (or '_' in rare subdomain CNAMEs, disallowed in TLD)
    /// - No leading or trailing hyphen in any label
    /// - Final TLD label must be >= 2 chars and not purely numeric (rejects IPv4 addresses like 192.168.1.1)
    /// </summary>
    public static bool IsValidDomainHostname(ReadOnlySpan<char> domain)
    {
        if (domain.Length < 4 || domain.Length > 253)
        {
            return false;
        }

        int labelCount = 0;
        int labelLength = 0;
        int lastLabelStart = 0;

        for (int i = 0; i < domain.Length; i++)
        {
            char c = domain[i];
            if (c == '.')
            {
                if (labelLength == 0 || labelLength > 63 || domain[i - 1] == '-')
                {
                    return false;
                }
                labelCount++;
                labelLength = 0;
                lastLabelStart = i + 1;
                continue;
            }

            if (labelLength == 0 && c == '-')
            {
                return false;
            }

            bool isValidChar = (c >= 'a' && c <= 'z') ||
                               (c >= '0' && c <= '9') ||
                               c == '-';
            if (!isValidChar)
            {
                return false;
            }

            labelLength++;
        }

        if (labelLength == 0 || labelLength > 63 || domain[^1] == '-')
        {
            return false;
        }

        labelCount++;
        if (labelCount < 2)
        {
            return false;
        }

        // Validate TLD: at least 2 characters, and must contain at least one letter (rejects IPv4 literals)
        ReadOnlySpan<char> tld = domain[lastLabelStart..];
        if (tld.Length < 2)
        {
            return false;
        }

        bool tldHasLetter = false;
        for (int i = 0; i < tld.Length; i++)
        {
            if (tld[i] >= 'a' && tld[i] <= 'z')
            {
                tldHasLetter = true;
                break;
            }
        }

        return tldHasLetter;
    }

    private static void AddDomainWithApexAndWww(string normalizedDomain, HashSet<string> targetSet)
    {
        targetSet.Add(normalizedDomain);

        if (normalizedDomain.StartsWith("www.", StringComparison.Ordinal))
        {
            string withoutWww = normalizedDomain[4..];
            if (IsValidDomainHostname(withoutWww.AsSpan()) && !ReservedHostnames.Contains(withoutWww))
            {
                targetSet.Add(withoutWww);
            }
            return;
        }

        // Automatically cover www.<apex> when normalizedDomain is an apex domain (e.g., example.com or example.co.uk)
        if (IsRegistrableApexDomain(normalizedDomain))
        {
            string withWww = string.Concat("www.", normalizedDomain);
            if (withWww.Length <= 253)
            {
                targetSet.Add(withWww);
            }
        }
    }

    private static bool IsRegistrableApexDomain(string domain)
    {
        int firstDot = domain.IndexOf('.');
        if (firstDot < 0)
        {
            return false;
        }

        int secondDot = domain.IndexOf('.', firstDot + 1);
        if (secondDot < 0)
        {
            // Exactly 2 labels: e.g. "example.com"
            return true;
        }

        int thirdDot = domain.IndexOf('.', secondDot + 1);
        if (thirdDot < 0)
        {
            // 3 labels: check if trailing 2 labels form a compound ccTLD public suffix (e.g. "co.uk" in "example.co.uk")
            string suffix = domain[(firstDot + 1)..];
            return CommonCompoundPublicSuffixes.Contains(suffix);
        }

        return false;
    }

    private static int FindWhitespacePrefixedDoubleSlash(ReadOnlySpan<char> line)
    {
        for (int i = 1; i < line.Length - 1; i++)
        {
            if (line[i] == '/' && line[i + 1] == '/' && char.IsWhiteSpace(line[i - 1]))
            {
                return i - 1;
            }
        }
        return -1;
    }

    private static string ComputeSortedDomainsSha256(IReadOnlyList<string> sortedDomains)
    {
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] newline = "\n"u8.ToArray();

        for (int i = 0; i < sortedDomains.Count; i++)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(sortedDomains[i]);
            incremental.AppendData(utf8);
            incremental.AppendData(newline);
        }

        return Convert.ToHexString(incremental.GetHashAndReset());
    }
}
