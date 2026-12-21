using System.Text;
using Enkrateia.Core.Updating;
using Enkrateia.Platform.Linux.Desktop;
using Enkrateia.Platform.Linux.Ipc;
using Xunit;

namespace Enkrateia.Tests;

public sealed class FinalAuditHardeningTests
{
    [Theory]
    [InlineData("https://github.com/Sarcastic-0/Enkrateia/releases/download/v3.3.0/Enkrateia-v3.3.0-win-x64.zip", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/x.zip", true)]
    [InlineData("http://github.com/a/b/c.zip", false)]
    [InlineData("https://evil.example.com/Enkrateia.zip", false)]
    [InlineData("https://github.com.evil.example/a.zip", false)]
    [InlineData("https://notgithubusercontent.com/a.zip", false)]
    [InlineData("https://user:pw@github.com/a.zip", false)]
    [InlineData("https://github.com:8443/a.zip", false)]
    [InlineData("file:///C:/x.zip", false)]
    [InlineData("", false)]
    public void TrustedReleaseDownloadUrl_OnlyAllowsGitHubHttps(string url, bool expected)
    {
        Assert.Equal(expected, GitHubReleaseUpdater.IsTrustedReleaseDownloadUrl(url));
    }

    [Fact]
    public void PactlSinkInputs_CorkedNo_IsPlaying_CorkedYes_IsNot()
    {
        const string playing = "Sink Input #5\n\tDriver: protocol-native.c\n\tCorked: no\n\tMute: no\n";
        const string paused = "Sink Input #5\n\tDriver: protocol-native.c\n\tCorked: yes\n\tMute: no\n";

        Assert.True(LinuxDesktopMonitor.HasUncorkedSinkInput(playing));
        Assert.False(LinuxDesktopMonitor.HasUncorkedSinkInput(paused));
        Assert.False(LinuxDesktopMonitor.HasUncorkedSinkInput(""));
        Assert.False(LinuxDesktopMonitor.HasUncorkedSinkInput(null));
    }

    [Fact]
    public async Task UnixSocketBoundedLine_ReadsNormalLine_AndRejectsOversize()
    {
        using var ok = new StringReader("{\"a\":1}\r\nnext");
        Assert.Equal("{\"a\":1}", await UnixDomainSocketIpcServer.ReadBoundedLineAsync(ok, 1024, CancellationToken.None));

        using var big = new StringReader(new string('x', 5000) + "\n");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UnixDomainSocketIpcServer.ReadBoundedLineAsync(big, 1024, CancellationToken.None));
    }

    [Fact]
    public void LinuxUninstallScript_RemovesXdgAutostart_AndHasNoCrLf()
    {
        string root = FindRepoRoot();
        byte[] bytes = File.ReadAllBytes(Path.Combine(root, "scripts", "linux", "uninstall-cleanup.sh"));
        Assert.DoesNotContain((byte)13, bytes);
        Assert.Contains("/etc/xdg/autostart/enkrateia.desktop", Encoding.UTF8.GetString(bytes));
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Enkrateia.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        return dir ?? throw new DirectoryNotFoundException("Repo root not found.");
    }
}
