using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Enkrateia.Core.Models;

namespace Enkrateia.Core.Updating;

/// <summary>
/// IDLE-only GitHub Releases version checker for in-place Enkrateia binary upgrades.
/// Updates replace ONLY binaries under C:\Program Files\Enkrateia\, preserving 100% of C:\ProgramData\Enkrateia\.
/// </summary>
public sealed class GitHubReleaseUpdater
{
    /// <summary>
    /// Official Enkrateia GitHub repository ("owner/repo") queried automatically by the 1-click updater.
    /// </summary>
    public const string OfficialGitHubRepo = "Sarcastic-0/Enkrateia";

    /// <summary>
    /// Current shipped Enkrateia application version.
    /// </summary>
    public const string CurrentAppVersion = "3.3.1";

    public const string UpdateRepoUrlSettingKey = "update_repo_url";

    private readonly HttpClient _httpClient;

    public GitHubReleaseUpdater(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Enkrateia", GetCurrentVersionString()));
        }
    }

    public static string GetCurrentVersionString() => CurrentAppVersion;

    /// <summary>
    /// True only for HTTPS release-asset URLs hosted on github.com or *.githubusercontent.com.
    /// Guards the privileged in-place updater against arbitrary download hosts.
    /// </summary>
    public static bool IsTrustedReleaseDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort)
        {
            return false;
        }

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses 'https://github.com/owner/repo' (or 'owner/repo') into the GitHub Releases latest API URL.
    /// </summary>
    public static bool TryBuildLatestReleaseApiUrl(string? repoUrl, out string apiUrl)
    {
        apiUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            return false;
        }

        string trimmed = repoUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        string pathPart;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = uri.AbsolutePath.Trim('/');
        }
        else if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            pathPart = trimmed.Trim('/');
        }
        else
        {
            return false;
        }

        string[] segments = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool validSegments = segments.Length == 2 ||
                             (segments.Length == 3 && string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase));
        if (!validSegments)
        {
            return false;
        }

        apiUrl = $"https://api.github.com/repos/{segments[0]}/{segments[1]}/releases/latest";
        return true;
    }

    public static bool IsNewerVersion(string currentVersionText, string latestTagText)
    {
        if (!TryParseSemVer(currentVersionText, out Version? current) ||
            !TryParseSemVer(latestTagText, out Version? latest))
        {
            return false;
        }

        return latest > current;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string? repoUrl = null,
        string? currentVersionOverride = null,
        CancellationToken cancellationToken = default)
    {
        string currentVer = currentVersionOverride ?? GetCurrentVersionString();
        string effectiveRepo = string.IsNullOrWhiteSpace(repoUrl) ? OfficialGitHubRepo : repoUrl;
        if (!TryBuildLatestReleaseApiUrl(effectiveRepo, out string apiUrl))
        {
            return new UpdateCheckResult(
                UpdateAvailable: false,
                CurrentVersion: currentVer,
                LatestVersion: null,
                ReleaseNotesUrl: null,
                DownloadAssetUrl: null,
                Message: "Invalid GitHub repository configuration.");
        }

        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateAvailable: false,
                    CurrentVersion: currentVer,
                    LatestVersion: null,
                    ReleaseNotesUrl: null,
                    DownloadAssetUrl: null,
                    Message: $"GitHub Releases check returned HTTP {(int)response.StatusCode}.");
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseReleaseJson(json, currentVer);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateAvailable: false,
                CurrentVersion: currentVer,
                LatestVersion: null,
                ReleaseNotesUrl: null,
                DownloadAssetUrl: null,
                Message: $"Update check failed: {ex.Message}");
        }
    }

    public static UpdateCheckResult ParseReleaseJson(string releaseJson, string currentVersion) =>
        ParseReleaseJson(releaseJson, currentVersion, OperatingSystem.IsLinux());

    public static UpdateCheckResult ParseReleaseJson(string releaseJson, string currentVersion, bool isLinux)
    {
        using JsonDocument doc = JsonDocument.Parse(releaseJson);
        JsonElement root = doc.RootElement;

        string? tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() : null;
        string? htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) ? urlEl.GetString() : null;
        string? assetUrl = SelectBestAssetUrl(root, isLinux);

        if (string.IsNullOrWhiteSpace(tag))
        {
            return new UpdateCheckResult(false, currentVersion, null, htmlUrl, assetUrl, "No release tag found.");
        }

        bool isNewer = IsNewerVersion(currentVersion, tag);
        string dataDir = isLinux ? "/var/lib/enkrateia" : @"C:\ProgramData\Enkrateia\";
        string msg = isNewer
            ? $"New version available: {tag} (current: v{currentVersion}). Click 'Download & Install Update' to upgrade in place while preserving {dataDir}."
            : $"Enkrateia is up to date (v{currentVersion}, latest release: {tag}).";

        return new UpdateCheckResult(isNewer, currentVersion, tag, htmlUrl, assetUrl, msg);
    }

    public static string? SelectBestZipAssetUrl(JsonElement releaseRoot) =>
        SelectBestAssetUrl(releaseRoot, isLinux: false);

    public static string? SelectBestAssetUrl(JsonElement releaseRoot, bool isLinux)
    {
        if (!releaseRoot.TryGetProperty("assets", out JsonElement assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallbackAsset = null;
        foreach (JsonElement asset in assetsEl.EnumerateArray())
        {
            string? name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
            string? dl = asset.TryGetProperty("browser_download_url", out JsonElement dEl) ? dEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl))
            {
                continue;
            }

            if (isLinux)
            {
                if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.Contains("linux-x64", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("linux", StringComparison.OrdinalIgnoreCase))
                    {
                        return dl;
                    }
                    fallbackAsset ??= dl;
                }
            }
            else
            {
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("windows", StringComparison.OrdinalIgnoreCase))
                    {
                        return dl;
                    }
                    fallbackAsset ??= dl;
                }
            }
        }

        return fallbackAsset;
    }

    private static bool TryParseSemVer(string text, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string cleaned = text.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0) cleaned = cleaned[..dashIdx];

        return Version.TryParse(cleaned, out version);
    }
}
