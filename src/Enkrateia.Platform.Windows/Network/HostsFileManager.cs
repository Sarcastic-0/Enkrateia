using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// Manages strictly delimited sections inside C:\Windows\System32\drivers\etc\hosts:
///   # &gt;&gt;&gt; ENKRATEIA PERMANENT &lt;&lt;&lt; ... # &gt;&gt;&gt; ENKRATEIA PERMANENT END &lt;&lt;&lt;
///   # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt;   ... # &gt;&gt;&gt; ENKRATEIA SESSION END &lt;&lt;&lt;
/// Packs up to 9 domains per 0.0.0.0 line for fast Windows Dnscache parsing, preserves all user lines outside
/// managed sections, flushes DNS via DnsFlushResolverCache, and enforces 10-second SHA-256 tamper restoration.
/// </summary>
public sealed class HostsFileManager
{
    public const string PermanentStartMarker = "# >>> ENKRATEIA PERMANENT <<<";
    public const string PermanentEndMarker = "# >>> ENKRATEIA PERMANENT END <<<";
    public const string SessionStartMarker = "# >>> ENKRATEIA SESSION <<<";
    public const string SessionEndMarker = "# >>> ENKRATEIA SESSION END <<<";
    public const int MaxDomainsPerHostsLine = 9;

    private readonly string _hostsFilePath;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private string[] _desiredPermanentDomains = Array.Empty<string>();
    private string? _permanentNoteComment;
    private string[] _desiredSessionDomains = Array.Empty<string>();
    private byte[]? _expectedSha256;

    public HostsFileManager(string? hostsFilePath = null, ILogger? logger = null)
    {
        _hostsFilePath = string.IsNullOrWhiteSpace(hostsFilePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts")
            : Path.GetFullPath(hostsFilePath);
        _logger = logger;
    }

    public string HostsFilePath => _hostsFilePath;

    public async Task SetPermanentSectionAsync(
        IReadOnlyCollection<string> domains,
        string? noteComment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domains);

        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _desiredPermanentDomains = domains
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToArray();
            _permanentNoteComment = noteComment;

            await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task SetSessionSectionAsync(
        IReadOnlyCollection<string> domains,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domains);

        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _desiredSessionDomains = domains
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToArray();

            await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public Task ClearSessionSectionAsync(CancellationToken cancellationToken = default) =>
        SetSessionSectionAsync(Array.Empty<string>(), cancellationToken);

    /// <summary>
    /// Verifies the current hosts file against the expected SHA-256 digest; if tampered with or deleted,
    /// immediately restores the managed Enkrateia sections and flushes the OS DNS cache.
    /// When <paramref name="allowSessionSection"/> is false (IDLE or DOPAMINE_BREAK), guarantees
    /// # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt; is NEVER restored and strips any stale session section on disk
    /// while keeping # &gt;&gt;&gt; ENKRATEIA PERMANENT &lt;&lt;&lt; intact.
    /// Returns true if the file was intact, or false if tampering/stale-session drift was detected and repaired.
    /// </summary>
    public async Task<bool> VerifyAndRestoreIntegrityAsync(
        bool allowSessionSection = true,
        CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool staleSessionInMemory = !allowSessionSection && _desiredSessionDomains.Length > 0;
            if (staleSessionInMemory)
            {
                _desiredSessionDomains = Array.Empty<string>();
                await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (_expectedSha256 is null)
            {
                if (!allowSessionSection && File.Exists(_hostsFilePath))
                {
                    string existing = await ReadAllTextSharedAsync(_hostsFilePath, cancellationToken).ConfigureAwait(false);
                    if (existing.Contains(SessionStartMarker, StringComparison.Ordinal))
                    {
                        _logger?.LogWarning("Detected stale ENKRATEIA SESSION section in hosts during IDLE/Break; stripping cleanly.");
                        await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
                        return false;
                    }
                }
                return true;
            }

            if (!File.Exists(_hostsFilePath))
            {
                _logger?.LogWarning("Hosts file was missing at {Path}; restoring Enkrateia managed sections.", _hostsFilePath);
                await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            byte[] currentBytes = await File.ReadAllBytesAsync(_hostsFilePath, cancellationToken).ConfigureAwait(false);
            byte[] currentHash = SHA256.HashData(currentBytes);

            if (!allowSessionSection)
            {
                string currentText = Encoding.UTF8.GetString(currentBytes);
                if (currentText.Contains(SessionStartMarker, StringComparison.Ordinal))
                {
                    _logger?.LogWarning("Detected stale ENKRATEIA SESSION section in hosts during IDLE/Break; stripping cleanly.");
                    _desiredSessionDomains = Array.Empty<string>();
                    await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            if (CryptographicOperations.FixedTimeEquals(currentHash, _expectedSha256))
            {
                return true;
            }

            _logger?.LogWarning("Tampering detected in hosts file (SHA-256 mismatch); restoring managed sections immediately.");
            await RewriteHostsInternalAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Formats domains packed up to 9 domains per '0.0.0.0' line.
    /// </summary>
    public static string FormatDomainsPacked(
        IReadOnlyList<string> sortedDomains,
        string startMarker,
        string endMarker,
        string? noteComment = null)
    {
        if (sortedDomains.Count == 0 && string.IsNullOrWhiteSpace(noteComment))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Max(128, sortedDomains.Count * 24));
        sb.Append(startMarker).Append("\r\n");
        if (!string.IsNullOrWhiteSpace(noteComment))
        {
            sb.Append("# ").Append(noteComment.Replace("\r", "").Replace("\n", " ")).Append("\r\n");
        }

        for (int i = 0; i < sortedDomains.Count; i += MaxDomainsPerHostsLine)
        {
            sb.Append("0.0.0.0");
            int limit = Math.Min(sortedDomains.Count, i + MaxDomainsPerHostsLine);
            for (int j = i; j < limit; j++)
            {
                sb.Append(' ').Append(sortedDomains[j]);
            }
            sb.Append("\r\n");
        }

        sb.Append(endMarker).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Strips any existing Enkrateia managed blocks from raw hosts content while preserving user entries verbatim.
    /// </summary>
    public static string StripEnkrateiaSections(string existingContent)
    {
        if (string.IsNullOrEmpty(existingContent))
        {
            return string.Empty;
        }

        var cleanLines = new List<string>();
        bool insidePermanent = false;
        bool insideSession = false;

        using var reader = new StringReader(existingContent);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();

            if (string.Equals(trimmed, PermanentStartMarker, StringComparison.Ordinal))
            {
                insidePermanent = true;
                continue;
            }
            if (string.Equals(trimmed, PermanentEndMarker, StringComparison.Ordinal))
            {
                insidePermanent = false;
                continue;
            }

            if (string.Equals(trimmed, SessionStartMarker, StringComparison.Ordinal))
            {
                insideSession = true;
                continue;
            }
            if (string.Equals(trimmed, SessionEndMarker, StringComparison.Ordinal))
            {
                insideSession = false;
                continue;
            }

            if (!insidePermanent && !insideSession)
            {
                cleanLines.Add(line);
            }
        }

        // Trim trailing blank lines so repeated rewrites never accumulate empty lines
        while (cleanLines.Count > 0 && string.IsNullOrWhiteSpace(cleanLines[^1]))
        {
            cleanLines.RemoveAt(cleanLines.Count - 1);
        }

        return cleanLines.Count == 0
            ? string.Empty
            : string.Join("\r\n", cleanLines) + "\r\n";
    }

    public static Task FlushWindowsDnsCacheAsync()
    {
        try
        {
            if (OperatingSystem.IsWindows() && NativeDnsFlushResolverCache())
            {
                return Task.CompletedTask;
            }
        }
        catch
        {
            // Fallback to ipconfig /flushdns below
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/flushdns",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(3000);
        }
        catch
        {
            // Best-effort in unprivileged test environments
        }

        return Task.CompletedTask;
    }

    private async Task RewriteHostsInternalAsync(CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_hostsFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string existing = File.Exists(_hostsFilePath)
            ? await ReadAllTextSharedAsync(_hostsFilePath, cancellationToken).ConfigureAwait(false)
            : string.Empty;

        string strippedBase = StripEnkrateiaSections(existing);
        var builder = new StringBuilder(strippedBase.Length + (_desiredPermanentDomains.Length + _desiredSessionDomains.Length) * 24 + 256);

        if (strippedBase.Length > 0)
        {
            builder.Append(strippedBase).Append("\r\n");
        }

        string permanentBlock = FormatDomainsPacked(
            _desiredPermanentDomains,
            PermanentStartMarker,
            PermanentEndMarker,
            _permanentNoteComment);
        if (permanentBlock.Length > 0)
        {
            builder.Append(permanentBlock);
        }

        string sessionBlock = FormatDomainsPacked(
            _desiredSessionDomains,
            SessionStartMarker,
            SessionEndMarker);
        if (sessionBlock.Length > 0)
        {
            if (permanentBlock.Length > 0)
            {
                builder.Append("\r\n");
            }
            builder.Append(sessionBlock);
        }

        byte[] newBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(builder.ToString());
        byte[] newHash = SHA256.HashData(newBytes);

        // Skip redundant disk write if hosts already matches desired content byte-for-byte (prevents Dnscache lock contention)
        if (File.Exists(_hostsFilePath))
        {
            byte[] existingBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(existing);
            if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(existingBytes), newHash))
            {
                _expectedSha256 = newHash;
                return;
            }
        }

        await WriteBytesWithRetryAsync(_hostsFilePath, newBytes, cancellationToken).ConfigureAwait(false);
        _expectedSha256 = newHash;
    }

    private static async Task<string> ReadAllTextSharedAsync(string path, CancellationToken token)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await sr.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static async Task WriteBytesWithRetryAsync(string path, byte[] content, CancellationToken token)
    {
        // Clear ReadOnly attribute if set on hosts file
        if (File.Exists(path))
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }

        for (int attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                // Use FileShare.ReadWrite so Windows Dnscache / Defender read handles do not block clean hosts updates
                await using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(0);
                await fs.WriteAsync(content, token).ConfigureAwait(false);
                await fs.FlushAsync(token).ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < 8)
            {
                await Task.Delay(150 * attempt, token).ConfigureAwait(false);
            }
        }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeDnsFlushResolverCache();
}
