using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Catalog;
using VardyParty.Hosting;
using VardyParty.HomeUi;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// Client#367: a machine with no local-service gets "Install Local Service", through the same download and apply
/// path as the update.
/// </summary>
public sealed class InstallLocalServiceTests
{
    private const string Published = "9.8.7";
    private const string ApiBase = "https://api.fixture.example";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly List<string> _applied = [];
    private readonly List<string> _folders = [];
    private readonly List<UnixFileMode> _modes = [];
    private string? _serviceUrl;

    [Fact]
    public async Task Check_WhenNoLocalServiceExists_OffersAFirstInstall()
    {
        // Arrange
        var sut = Service(canInstall: true);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.NotNull(sut.Offer);
        Assert.True(sut.Offer.FirstInstall);
        Assert.Equal(Published, sut.Offer.Version);
    }

    [Fact]
    public async Task Check_WhenThisMachineCannotInstall_OffersNothing()
    {
        // Arrange
        var sut = Service(canInstall: false);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Offer);
    }

    /// <summary>Business rule: a device that already has a local-service, wherever it is, is not offered another.</summary>
    [Theory]
    [InlineData("https://192.168.55.20:5020")]
    [InlineData("https://127.0.0.1:5020")]
    public async Task Check_WhenALocalServiceIsFound_OffersNoInstall(string serviceUrl)
    {
        // Arrange
        _serviceUrl = serviceUrl;
        var sut = Service(canInstall: true);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Offer);
    }

    /// <summary>Business rule: a refused certificate means a local-service is there.</summary>
    [Fact]
    public async Task Check_WhenALocalServiceWasRefused_OffersNoInstall()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.NoteRefusal(_fixture.Create<string>());
        var sut = Service(canInstall: true, trust);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Offer);
    }

    /// <summary>Business rule: a device that already trusts a local-service has one, even while it is off.</summary>
    [Fact]
    public async Task Check_WhenALocalServiceIsAlreadyTrusted_OffersNoInstall()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), null);
        var sut = Service(canInstall: true, trust);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Offer);
    }

    /// <summary>Root installs the file, so no other account may be able to prepare or swap it.</summary>
    [Fact(Timeout = 30000)]
    public async Task TheDownload_GoesIntoANewPrivateFolder_AndIsRemovedAfterwards()
    {
        // Arrange
        var sut = Service(canInstall: true);
        sut.HealthProbeInterval = TimeSpan.FromMilliseconds(10);
        await sut.CheckAsync();
        var offer = sut.Offer!;

        // Act
        await sut.InstallAsync(offer, CancellationToken.None);
        _serviceUrl = null;
        await sut.InstallAsync(offer, CancellationToken.None);

        // Assert
        Assert.NotEqual(_folders[0], _folders[1]);
        Assert.All(_folders, folder => Assert.False(Directory.Exists(folder)));
        Assert.All(_folders, folder => Assert.NotEqual(Path.Combine(Path.GetTempPath(), "VardyParty"), folder));
        Assert.All(_modes, mode => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void CanFirstInstall_NeedsSnapdAndThePrompt_AndNoHelperYet(bool snap, bool pkexec, bool installed, bool expected)
    {
        // Arrange
        bool Exists(string path) => path.EndsWith("snap", StringComparison.Ordinal) ? snap : pkexec;

        // Act
        var can = LocalServiceSnapSideload.CanFirstInstall(Exists, () => installed);

        // Assert
        Assert.Equal(expected, can);
    }

    [Fact]
    public async Task TheButton_IsHiddenOnceALocalServiceTurnsUp()
    {
        // Arrange
        var service = Service(canInstall: true);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();

        // Act
        sut.SetLocalServiceFound(true);
        sut.FlushPendingApply();

        // Assert
        Assert.False(sut.ShowLocalServiceUpdateButton);
    }

    /// <summary>End to end: the real update service and view model, from the offer to the answering service.</summary>
    [Fact(Timeout = 30000)]
    public async Task PressingInstall_DownloadsAndAppliesTheHelper_ThenTheButtonGoes()
    {
        // Arrange
        var service = Service(canInstall: true);
        service.HealthProbeInterval = TimeSpan.FromMilliseconds(10);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();
        var label = sut.LocalServiceUpdateButtonLabel;

        // Act
        sut.RequestLocalServiceUpdate();
        while (service.Offer is not null || !sut.LocalServiceUpdateIdle)
        {
            await Task.Delay(10);
            sut.FlushPendingApply();
        }

        // Assert
        Assert.Equal($"Install Local Service {Published}", label);
        Assert.Equal(["helper-bytes"], _applied);
        Assert.False(sut.ShowLocalServiceUpdateButton);
    }

    private LocalServiceUpdateService Service(bool canInstall, ILocalServiceTrust? trust = null)
    {
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(p => p.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _serviceUrl);
        play.Setup(p => p.GetDiscoveredServiceVersionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _serviceUrl is null ? null : Published);
        var applier = _fixture.GetMock<ILocalServicePackageApplier>();
        applier.Setup(a => a.CanApply(It.IsAny<DesktopUpdatePlatform>())).Returns(false);
        applier.Setup(a => a.CanInstall(It.IsAny<DesktopUpdatePlatform>())).Returns(canInstall);
        applier.Setup(a => a.ApplyAsync(It.IsAny<string>(), It.IsAny<LocalServiceUpdateOffer>(), It.IsAny<CancellationToken>()))
            .Returns((string path, LocalServiceUpdateOffer _, CancellationToken _) =>
            {
                _applied.Add(File.ReadAllText(path));
                var folder = Path.GetDirectoryName(path)!;
                _folders.Add(folder);
                if (!OperatingSystem.IsWindows())
                {
                    _modes.Add(File.GetUnixFileMode(folder));
                }

                _serviceUrl = "https://127.0.0.1:5020";
                return Task.CompletedTask;
            });
        var http = _fixture.GetMock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(LocalServiceUpdateService.HttpClientName))
            .Returns(() => new HttpClient(new Catalog()) { BaseAddress = new Uri(ApiBase) });
        return new LocalServiceUpdateService(
            http.Object,
            play.Object,
            applier.Object,
            Microsoft.Extensions.Options.Options.Create(new APISettings { HeadlessBaseUrl = ApiBase }),
            NullLogger<LocalServiceUpdateService>.Instance,
            trust);
    }

    private HomeViewModel Home(ILocalServiceUpdateService updates)
    {
        var filter = _fixture.GetMock<ILeagueFilterService>();
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(filter.Object, sounds, notifications, dns, health);
        return new HomeViewModel(
            filter.Object,
            menu,
            _fixture.GetMock<IBadgeImageLoader>().Object,
            _fixture.GetMock<IHomeAssetLocator>().Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            NullLogger<HomeViewModel>.Instance,
            new NullDesktopUpdateService(),
            localServiceUpdates: updates);
    }

    private sealed class Catalog : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var entry = new { version = Published, downloadPath = "/d/helper" };
            var body = request.RequestUri!.AbsolutePath == LocalServiceUpdatePolicy.CatalogPath
                ? JsonSerializer.Serialize(new { windows = entry, linux = entry, linuxArm64 = entry })
                : "helper-bytes";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
