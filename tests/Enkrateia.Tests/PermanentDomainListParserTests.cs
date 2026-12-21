using Enkrateia.Core.DomainParsing;
using Xunit;

namespace Enkrateia.Tests;

public sealed class PermanentDomainListParserTests
{
    [Fact]
    public void ParseLines_NormalizesHostsUrlsCommentsAndCoversApexAndWww()
    {
        var parser = new PermanentDomainListParser();
        string[] input =
        [
            "# Comment header",
            "// Another comment",
            "   ",
            "127.0.0.1 localhost",
            "255.255.255.255 broadcasthost",
            "::1 ip6-localhost",
            "0.0.0.0 0.0.0.0",
            "0.0.0.0 Example.COM # inline hash comment",
            "127.0.0.1 www.badsite.org // inline double-slash comment",
            "https://Sub.Portal.Net:8443/some/path?query=1 // keep https scheme intact before stripping!",
            "http://user:pass@distraction.co.uk/feed",
            "not_a_valid_domain",
            "192.168.1.50"
        ];

        DomainParseResult result = parser.ParseLines(input);

        Assert.Contains("example.com", result.Domains);
        Assert.Contains("www.example.com", result.Domains);
        Assert.Contains("badsite.org", result.Domains);
        Assert.Contains("www.badsite.org", result.Domains);
        Assert.Contains("sub.portal.net", result.Domains);
        Assert.DoesNotContain("www.sub.portal.net", result.Domains);
        Assert.Contains("distraction.co.uk", result.Domains);
        Assert.Contains("www.distraction.co.uk", result.Domains);

        // Ensure loopback, reserved names, and IP literals are never emitted
        Assert.DoesNotContain("localhost", result.Domains);
        Assert.DoesNotContain("broadcasthost", result.Domains);
        Assert.DoesNotContain("ip6-localhost", result.Domains);
        Assert.DoesNotContain("0.0.0.0", result.Domains);
        Assert.DoesNotContain("192.168.1.50", result.Domains);
        Assert.False(result.ExceedsRecommendedHostsThreshold);
    }

    [Fact]
    public async Task ParseDirectoryAsync_LoadsTxtCsvAndListFiles_AndIgnoresReadmeTxt()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EnkrateiaParserTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "README.txt"),
                "Drop domain files such as example.com into this permanent folder.");

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "hosts-block.txt"),
                "0.0.0.0 alpha-block.com\n127.0.0.1 beta-block.net\n");

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "categorized.csv"),
                "domain,category\n\"https://gamma-block.org/path\",nsfw\n");

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "custom.list"),
                "www.delta-block.io\n");

            var parser = new PermanentDomainListParser();
            DomainParseResult result = await parser.ParseDirectoryAsync(tempDir);

            Assert.Equal(3, result.ScannedFileCount);
            Assert.DoesNotContain("example.com", result.Domains);
            Assert.Contains("alpha-block.com", result.Domains);
            Assert.Contains("www.alpha-block.com", result.Domains);
            Assert.Contains("beta-block.net", result.Domains);
            Assert.Contains("gamma-block.org", result.Domains);
            Assert.Contains("delta-block.io", result.Domains);
            Assert.Contains("www.delta-block.io", result.Domains);
            Assert.Equal(8, result.Domains.Count);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ParseLines_Over50000Domains_RaisesDnsSinkholeAdvisory()
    {
        var parser = new PermanentDomainListParser();
        IEnumerable<string> largeInput = Enumerable
            .Range(1, 26_000)
            .Select(i => $"0.0.0.0 site-{i}.com");

        // 26,000 apex domains expand to 52,000 (apex + www), exceeding the 50,000 threshold
        DomainParseResult result = parser.ParseLines(largeInput);

        Assert.Equal(52_000, result.Domains.Count);
        Assert.True(result.ExceedsRecommendedHostsThreshold);
        Assert.NotNull(result.AdvisoryMessage);
        Assert.Contains("127.0.0.1:53", result.AdvisoryMessage);
    }
}
