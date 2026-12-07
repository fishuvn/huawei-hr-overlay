using System.Text.Json;
using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class GitHubUpdateServiceTests
{
    [Theory]
    [InlineData("v2.0.0", 2, 0, 0)]
    [InlineData("2.1.3-beta.1+abc", 2, 1, 3)]
    [InlineData("1.4", 1, 4, 0)]
    public void TryParseVersion_ValidStrings_Parses(string raw, int major, int minor, int build)
    {
        bool ok = GitHubUpdateService.TryParseVersion(raw, out var version);

        Assert.True(ok);
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("v1")]
    public void TryParseVersion_InvalidStrings_ReturnsFalse(string raw)
    {
        Assert.False(GitHubUpdateService.TryParseVersion(raw, out _));
    }

    [Theory]
    [InlineData(AppBuildVariant.WindowsFull, "HuaweiHROverlay-v2.1.0-win-x64.exe")]
    [InlineData(AppBuildVariant.WindowsLite, "HuaweiHROverlay-v2.1.0-win-x64-lite.exe")]
    [InlineData(AppBuildVariant.LinuxDeb, "HuaweiHROverlay-v2.1.0-linux-x64.deb")]
    [InlineData(AppBuildVariant.LinuxRpm, "HuaweiHROverlay-v2.1.0-linux-x64.rpm")]
    [InlineData(AppBuildVariant.LinuxTarball, "HuaweiHROverlay-v2.1.0-linux-x64.tar.gz")]
    [InlineData(AppBuildVariant.MacArm64, "HuaweiHROverlay-v2.1.0-macos-arm64.dmg")]
    [InlineData(AppBuildVariant.MacX64, "HuaweiHROverlay-v2.1.0-macos-x64.dmg")]
    public void ParseReleaseDocument_SelectsPlatformAssetAndDetectsUpdate(AppBuildVariant variant, string expectedAsset)
    {
        const string json = """
        {
          "tag_name": "v2.1.0",
          "name": "Huawei HR Overlay v2.1.0",
          "html_url": "https://github.com/fishuvn/huawei-hr-overlay/releases/tag/v2.1.0",
          "draft": false,
          "prerelease": false,
          "body": "## Changes\n- Better reliability",
          "assets": [
            { "name": "HuaweiHROverlay-v2.1.0-win-x64.exe", "browser_download_url": "https://example.test/win-full.exe", "size": 110000000, "digest": "sha256:aaaa" },
            { "name": "HuaweiHROverlay-v2.1.0-win-x64-lite.exe", "browser_download_url": "https://example.test/win-lite.exe", "size": 25000000, "digest": "sha256:bbbb" },
            { "name": "HuaweiHROverlay-v2.1.0-linux-x64.deb", "browser_download_url": "https://example.test/linux.deb", "size": 29000000, "digest": "sha256:cccc" },
            { "name": "HuaweiHROverlay-v2.1.0-linux-x64.rpm", "browser_download_url": "https://example.test/linux.rpm", "size": 29000000, "digest": "sha256:dddd" },
            { "name": "HuaweiHROverlay-v2.1.0-linux-x64.tar.gz", "browser_download_url": "https://example.test/linux.tar.gz", "size": 35000000, "digest": "sha256:eeee" },
            { "name": "HuaweiHROverlay-v2.1.0-macos-arm64.dmg", "browser_download_url": "https://example.test/mac-arm64.dmg", "size": 42000000, "digest": "sha256:ffff" },
            { "name": "HuaweiHROverlay-v2.1.0-macos-x64.dmg", "browser_download_url": "https://example.test/mac-x64.dmg", "size": 43000000, "digest": "sha256:1111" }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = GitHubUpdateService.ParseReleaseDocument(doc.RootElement, "2.0.0", variant);

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal("2.1.0", result.LatestVersion);
        Assert.NotNull(result.SelectedAsset);
        Assert.Equal(expectedAsset, result.SelectedAsset!.Name);
        Assert.False(string.IsNullOrEmpty(result.SelectedAsset.Sha256Hex));
    }
}
