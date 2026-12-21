using System.Text.Json;
using System.Text.Json.Serialization;

namespace Enkrateia.Core.DomainParsing;

public sealed class AllowlistDomainsConfig
{
    [JsonPropertyName("domains")]
    public string[] Domains { get; set; } = DefaultEssentialDomains;

    public static readonly string[] DefaultEssentialDomains =
    [
        "google.com",
        "gemini.google.com",
        "googleapis.com",
        "gstatic.com",
        "accounts.google.com",
        "googleusercontent.com",
        "gvt1.com",
        "gvt2.com",
        "ggpht.com",
        "github.com",
        "githubusercontent.com",
        "githubassets.com",
        "microsoft.com",
        "live.com",
        "msftconnecttest.com",
        "windowsupdate.com",
        "cloudflare.com",
        "stackoverflow.com",
        "openai.com",
        "chatgpt.com",
        "claude.ai",
        "anthropic.com",
        "npmjs.org",
        "nuget.org",
        "pypi.org",
        "wikipedia.org"
    ];
}

/// <summary>
/// Loads essential allowlist domains from config/allowlist-domains.json (falling back safely to built-in defaults).
/// </summary>
public static class AllowlistDomainsLoader
{
    public static IReadOnlyList<string> Load(string? configJsonPath = null)
    {
        string[] raw = AllowlistDomainsConfig.DefaultEssentialDomains;

        if (!string.IsNullOrWhiteSpace(configJsonPath) && File.Exists(configJsonPath))
        {
            try
            {
                string json = File.ReadAllText(configJsonPath);
                AllowlistDomainsConfig? parsed = JsonSerializer.Deserialize<AllowlistDomainsConfig>(json);
                if (parsed?.Domains is { Length: > 0 })
                {
                    raw = parsed.Domains;
                }
            }
            catch
            {
            }
        }

        return raw
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
