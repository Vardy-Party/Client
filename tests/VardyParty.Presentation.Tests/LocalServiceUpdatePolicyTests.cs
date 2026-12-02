using System;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class LocalServiceUpdatePolicyTests
{
    [Theory]
    [InlineData("1.1.31", "1.1.30", true)]
    [InlineData("1.1.30", "1.1.30", false)]
    [InlineData("1.1.29", "1.1.30", false)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.1.30", null, true)]
    [InlineData("not-a-version", "1.0.0", false)]
    public void IsNewerVersion_ComparesSemVer(string published, string? installed, bool expected) =>
        Assert.Equal(expected, LocalServiceUpdatePolicy.IsNewerVersion(published, installed));

    [Fact]
    public void SelectOffer_Windows_WhenCatalogAhead()
    {
        var catalog = new HelpersCatalogResponse
        {
            Windows = new HelperCatalogEntryResponse
            {
                Version = "1.1.31",
                DownloadPath = "/api/installers/helpers/windows"
            }
        };

        var offer = LocalServiceUpdatePolicy.SelectOffer(
            catalog,
            "1.1.30",
            DesktopUpdatePlatform.Windows);

        Assert.NotNull(offer);
        Assert.Equal("1.1.31", offer!.Version);
        Assert.Equal("/api/installers/helpers/windows", offer.DownloadPath);
        Assert.Equal(DesktopUpdatePlatform.Windows, offer.Platform);
    }

    [Fact]
    public void SelectOffer_LinuxArm64_PicksMatchingRow()
    {
        var catalog = new HelpersCatalogResponse
        {
            Linux = new HelperCatalogEntryResponse
            {
                Version = "9.9.9",
                DownloadPath = "/api/installers/helpers/linux"
            },
            LinuxArm64 = new HelperCatalogEntryResponse
            {
                Version = "1.2.3",
                DownloadPath = "/api/installers/helpers/linux-arm64"
            }
        };

        var offer = LocalServiceUpdatePolicy.SelectOffer(
            catalog,
            "1.0.0",
            DesktopUpdatePlatform.LinuxArm64);

        Assert.NotNull(offer);
        Assert.Equal("1.2.3", offer!.Version);
        Assert.Contains("linux-arm64", offer.DownloadPath, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectOffer_ReturnsNull_WhenInstalledCurrent()
    {
        var catalog = new HelpersCatalogResponse
        {
            Windows = new HelperCatalogEntryResponse
            {
                Version = "1.1.30",
                DownloadPath = "/api/installers/helpers/windows"
            }
        };

        Assert.Null(LocalServiceUpdatePolicy.SelectOffer(
            catalog,
            "1.1.30",
            DesktopUpdatePlatform.Windows));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5019", true)]
    [InlineData("http://localhost:5019/", true)]
    [InlineData("http://[::1]:5019", true)]
    [InlineData("https://other-host.example.test:5019", false)]
    [InlineData("not-a-url", false)]
    [InlineData(null, false)]
    public void IsSameMachineHost_Loopback(string? url, bool expected) =>
        Assert.Equal(expected, LocalServiceUpdatePolicy.IsSameMachineHost(url));

    [Fact]
    public void IsAllowedApiDownloadUrl_RequiresConfiguredHost()
    {
        Assert.True(LocalServiceUpdatePolicy.IsAllowedApiDownloadUrl(
            "https://vardyparty.jonbreen.uk/api/installers/helpers/windows",
            "https://vardyparty.jonbreen.uk"));
        Assert.False(LocalServiceUpdatePolicy.IsAllowedApiDownloadUrl(
            "https://evil.example/api/installers/helpers/windows",
            "https://vardyparty.jonbreen.uk"));
    }
}
