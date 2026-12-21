using System.Security.Cryptography;
using System.Text;

namespace Enkrateia.Platform.Linux.Network;

/// <summary>
/// Manages strictly delimited # &gt;&gt;&gt; ENKRATEIA PERMANENT &lt;&lt;&lt; and # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt;
/// sections in /etc/hosts (packing 9 domains per 0.0.0.0 line) with SHA-256 tamper verification &amp; state-aware restoration.
/// </summary>
public sealed class LinuxHostsFileManager
{
    public const string PermanentStartMarker = "# >>> ENKRATEIA PERMANENT <<<";
    public const string PermanentEndMarker = "# <<< ENKRATEIA PERMANENT >>>";
    public const string SessionStartMarker = "# >>> ENKRATEIA SESSION <<<";
    public const string SessionEndMarker = "# <<< ENKRATEIA SESSION >>>";
    public const int DomainsPerLine = 9;

    private readonly string _hostsPath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private string[] _permanentDomains = Array.Empty<string>();
    private string[] _sessionDomains = Array.Empty<string>();
    private string? _expectedFileSha256;

    public LinuxHostsFileManager(string hostsFilePath = "/etc/hosts")
    {
        _hostsPath = hostsFilePath;
    }

    public async Task ApplyPermanentDomainsAsync(IReadOnlyCollection<string> domains, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _permanentDomains = domains.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await RewriteHostsLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ApplySessionDomainsAsync(IReadOnlyCollection<string> domains, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _sessionDomains = domains.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await RewriteHostsLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ClearSessionDomainsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _sessionDomains = Array.Empty<string>();
            await RewriteHostsLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> VerifyAndRestoreIntegrityAsync(bool sessionBlocksShouldBeActive, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!sessionBlocksShouldBeActive && _sessionDomains.Length > 0)
            {
                _sessionDomains = Array.Empty<string>();
            }

            if (!File.Exists(_hostsPath))
            {
                await RewriteHostsLockedAsync(ct).ConfigureAwait(false);
                return true;
            }

            string currentContent = await File.ReadAllTextAsync(_hostsPath, ct).ConfigureAwait(false);
            bool hasStaleSession = !sessionBlocksShouldBeActive && currentContent.Contains(SessionStartMarker, StringComparison.Ordinal);
            string actualHash = ComputeSha256(currentContent);

            if (hasStaleSession || (_expectedFileSha256 is not null && !string.Equals(actualHash, _expectedFileSha256, StringComparison.Ordinal)))
            {
                await RewriteHostsLockedAsync(ct).ConfigureAwait(false);
                return true;
            }

            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task RewriteHostsLockedAsync(CancellationToken ct)
    {
        string existing = File.Exists(_hostsPath)
            ? await File.ReadAllTextAsync(_hostsPath, ct).ConfigureAwait(false)
            : "127.0.0.1 localhost\n::1 localhost\n";

        string userBase = StripManagedSections(existing).TrimEnd();
        var sb = new StringBuilder(userBase.Length + (_permanentDomains.Length + _sessionDomains.Length) * 24 + 256);
        sb.Append(userBase);
        sb.Append('\n');

        if (_permanentDomains.Length > 0)
        {
            sb.Append('\n').Append(PermanentStartMarker).Append('\n');
            AppendPackedDomains(sb, _permanentDomains);
            sb.Append(PermanentEndMarker).Append('\n');
        }

        if (_sessionDomains.Length > 0)
        {
            sb.Append('\n').Append(SessionStartMarker).Append('\n');
            AppendPackedDomains(sb, _sessionDomains);
            sb.Append(SessionEndMarker).Append('\n');
        }

        string nextContent = sb.ToString();
        string nextHash = ComputeSha256(nextContent);

        if (!string.Equals(ComputeSha256(existing), nextHash, StringComparison.Ordinal))
        {
            string? parent = Path.GetDirectoryName(_hostsPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            await File.WriteAllTextAsync(_hostsPath, nextContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        }

        _expectedFileSha256 = nextHash;
    }

    private static void AppendPackedDomains(StringBuilder sb, string[] domains)
    {
        for (int i = 0; i < domains.Length; i += DomainsPerLine)
        {
            sb.Append("0.0.0.0");
            int end = Math.Min(i + DomainsPerLine, domains.Length);
            for (int j = i; j < end; j++)
            {
                sb.Append(' ').Append(domains[j]);
            }
            sb.Append('\n');
        }
    }

    public static string StripManagedSections(string content)
    {
        var sb = new StringBuilder(content.Length);
        bool inPerm = false;
        bool inSess = false;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed == PermanentStartMarker) { inPerm = true; continue; }
            if (trimmed == PermanentEndMarker) { inPerm = false; continue; }
            if (trimmed == SessionStartMarker) { inSess = true; continue; }
            if (trimmed == SessionEndMarker) { inSess = false; continue; }
            if (!inPerm && !inSess) sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    private static string ComputeSha256(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash);
    }
}
