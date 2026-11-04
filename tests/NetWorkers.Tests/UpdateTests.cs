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
    public void FinishUpdate_IgnoresArbitraryPath()
    {
        var victim = Path.GetTempFileName();
        try
        {
            UpdateService.FinishUpdate(-1, victim);
            Assert.True(File.Exists(victim), "Komut satırından verilen başka bir dosya silinmemeli");
        }
        finally
        {
            File.Delete(victim);
        }
    }
}
