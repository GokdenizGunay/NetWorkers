using System.IO;
using System.Text.Json;
using NetWorkers.Services;
using Xunit;

namespace NetWorkers.Tests;

public class UpdateTests
{
    private static string Release(string tag, string assetName = "NetWorkers.exe") => $$"""
        {"tag_name":"{{tag}}","html_url":"https://github.com/x/y/releases/tag/{{tag}}",
         "assets":[{"name":"{{assetName}}","size":123,"browser_download_url":"https://github.com/x/y/{{assetName}}","digest":"sha256:ABC"}]}
        """;

    private static UpdateCheckResult Parse(string json, out UpdateInfo? update)
    {
        using var doc = JsonDocument.Parse(json);
        return UpdateService.ParseRelease(doc.RootElement, new Version(1, 0, 0), out update);
    }

    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("26-v1.1.0", 1, 1, 0)]
    public void ParseTag_ReadsVersion(string tag, int major, int minor, int build) =>
        Assert.Equal(new Version(major, minor, build), UpdateService.ParseTag(tag));

    [Fact]
    public void ParseTag_RejectsGarbage() => Assert.Null(UpdateService.ParseTag("son-surum"));

    [Fact]
    public void NewerRelease_IsOffered_WithHash()
    {
        Assert.Equal(UpdateCheckResult.UpdateAvailable, Parse(Release("v1.0.1"), out var update));
        Assert.Equal(new Version(1, 0, 1), update!.Version);
        Assert.Equal("ABC", update.Sha256);
        Assert.Equal(123, update.Size);
    }

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("v0.9.9")]
    public void SameOrOlderRelease_IsNotOffered(string tag)
    {
        Assert.Equal(UpdateCheckResult.UpToDate, Parse(Release(tag), out var update));
        Assert.Null(update);
    }

    [Fact]
    public void ReleaseWithoutExe_Fails()
    {
        Assert.Equal(UpdateCheckResult.Failed, Parse(Release("v2.0.0", "kaynak.zip"), out var update));
        Assert.Null(update);
    }

    [Fact]
    public void RemoveReplaced_IgnoresFilesThatAreNotNetWorkers()
    {
        var text = Path.GetTempFileName();
        var other = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), other);
        try
        {
            UpdateService.RemoveReplaced([text, other]);
            Assert.True(File.Exists(text) && File.Exists(other), "Komut satırından verilen başka bir dosya silinmemeli");
        }
        finally
        {
            File.Delete(text);
            File.Delete(other);
        }
    }

    [Theory]
    [InlineData("https://github.com/GokdenizGunay/NetWorkers/releases/download/v1.4.0/NetWorkers-Kurulum.exe", true)]
    [InlineData("https://github.com/baskasi/NetWorkers/releases/download/v1.4.0/NetWorkers-Kurulum.exe", false)]
    [InlineData("https://github.com.kotu.example/GokdenizGunay/NetWorkers/releases/download/x.exe", false)]
    [InlineData("http://github.com/GokdenizGunay/NetWorkers/releases/download/x.exe", false)]
    public void Service_InstallsOnlyFromThisRepository(string url, bool trusted) =>
        Assert.Equal(trusted, UpdateService.IsTrusted(new UpdateInfo(new Version(1, 4, 0), url, 100, new string('a', 64), ""), false));

    [Fact]
    public void Service_RequiresHash() =>
        Assert.False(UpdateService.IsTrusted(new UpdateInfo(new Version(1, 4, 0), UpdateService.DownloadPrefix + "x.exe", 100, null, ""), false));
}
