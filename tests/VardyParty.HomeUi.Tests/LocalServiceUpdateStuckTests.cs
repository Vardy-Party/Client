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
/// Client#376: the package call did not return although the new service was running, and the button stayed busy.
/// </summary>
public sealed class LocalServiceUpdateStuckTests
{
    private const string Old = "9.8.6";
    private const string Published = "9.8.7";
    private const string ApiBase = "https://api.fixture.example";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly List<string> _failures = [];
    private readonly TaskCompletionSource _package = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _applying = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _running = Old;
    private string _download = "";
    private int _forgotten;
    private int _peeks;

    [Fact(Timeout = 30000)]
    public async Task Install_WhenThePackageCallNeverReturns_FinishesOnceTheNewVersionAnswers()
    {
        // Arrange
        var sut = await Service();
        var install = sut.InstallAsync(sut.Offer!, CancellationToken.None);
        await _applying.Task;

        // Act
        _running = Published;
        await install;

        // Assert
        Assert.Null(sut.Offer);
        Assert.Empty(_failures);
        Assert.False(_package.Task.IsCompleted);
        Assert.False(File.Exists(_download));
    }

    /// <summary>Business rule: the app keeps using the old service until the new one answers.</summary>
    [Fact(Timeout = 30000)]
    public async Task Install_WhileTheInstallerRuns_DoesNotForgetTheService()
    {
        // Arrange
        var sut = await Service();
        var install = sut.InstallAsync(sut.Offer!, CancellationToken.None);
        while (_peeks < 3)
        {
            await Task.Delay(10);
        }

        var whileRunning = _forgotten;

        // Act
        _running = Published;
        await install;

        // Assert
        Assert.Equal(0, whileRunning);
        Assert.Equal(1, _forgotten);
    }

    /// <summary>Business rule: with neither the call returning nor the new version, the viewer is told.</summary>
    [Fact(Timeout = 30000)]
    public async Task Install_WhenNothingHappens_GivesUpWithAMessageAndKeepsTheFileUntilTheCallEnds()
    {
        // Arrange
        var sut = await Service();
        sut.ApplyTimeout = TimeSpan.FromMilliseconds(200);
        var offer = sut.Offer!;

        // Act
        await sut.InstallAsync(offer, CancellationToken.None);

        // Assert
        Assert.Equal(offer, sut.Offer);
        Assert.Contains(Published, Assert.Single(_failures), StringComparison.Ordinal);
        Assert.True(File.Exists(_download));
        _package.SetResult();
        while (File.Exists(_download))
        {
            await Task.Delay(10);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task Install_WhenTheProbeFailsWhileInstalling_KeepsWatching()
    {
        // Arrange
        var sut = await Service(failFirstProbes: 3);
        var install = sut.InstallAsync(sut.Offer!, CancellationToken.None);
        await _applying.Task;

        // Act
        _running = Published;
        await install;

        // Assert
        Assert.Null(sut.Offer);
    }

    [Fact(Timeout = 30000)]
    public async Task Install_WhenThePackageCallFails_StillThrows()
    {
        // Arrange
        var sut = await Service();
        var failure = new InvalidOperationException(_fixture.Create<string>());
        _package.SetException(failure);

        // Act
        var error = await Record.ExceptionAsync(() => sut.InstallAsync(sut.Offer!, CancellationToken.None));

        // Assert
        Assert.Same(failure, error);
        Assert.False(File.Exists(_download));
    }

    /// <summary>End to end: the real update service and view model lose the button and the Menu star.</summary>
    [Fact(Timeout = 30000)]
    public async Task PressingUpdate_WhenThePackageCallNeverReturns_ClearsTheButtonAndTheStar()
    {
        // Arrange
        var service = await Service(check: false);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();
        var star = sut.HasAnyUpdateAvailable;

        // Act
        sut.RequestLocalServiceUpdate();
        await _applying.Task;
        _running = Published;
        while (service.Offer is not null || !sut.LocalServiceUpdateIdle)
        {
            await Task.Delay(10);
            sut.FlushPendingApply();
        }

        // Assert
        Assert.True(star);
        Assert.False(sut.ShowLocalServiceUpdateButton);
        Assert.False(sut.HasAnyUpdateAvailable);
    }

    /// <summary>End to end: the viewer sees each step and then the new version, without opening the Menu.</summary>
    [Theory(Timeout = 30000)]
    [InlineData(false, "Updating Local Service 9.8.7: ", "Local Service updated to 9.8.7.")]
    [InlineData(true, "Installing Local Service 9.8.7: ", "Local Service 9.8.7 is installed.")]
    public async Task TheViewer_SeesProgressThenSuccess(bool firstInstall, string prefix, string success)
    {
        // Arrange
        var service = await Service(check: false, firstInstall: firstInstall);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();
        var seen = Watch(sut);

        // Act
        sut.RequestLocalServiceUpdate();
        await _applying.Task;
        sut.FlushPendingApply();
        _package.SetResult();
        _running = Published;
        await Finished(sut);

        // Assert
        Assert.Equal(prefix + "downloading…", seen[0]);
        Assert.Contains(seen, text => text.StartsWith(prefix + "installing…", StringComparison.Ordinal));
        Assert.Equal(success, sut.LocalServiceStatus);
        Assert.False(sut.LocalServiceStatusIsError);
        Assert.True(sut.CanDismissLocalServiceStatus);
    }

    /// <summary>Business rule: a failed or cancelled install is shown as failed, with what to do next.</summary>
    [Fact(Timeout = 30000)]
    public async Task ACancelledPrompt_IsShownAsFailed()
    {
        // Arrange
        var service = await Service(check: false);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();
        var reason = LocalServiceSnapSideload.DescribeInstallFailure(126, _fixture.Create<string>());
        _package.SetException(new InvalidOperationException(reason));

        // Act
        sut.RequestLocalServiceUpdate();
        await Finished(sut);

        // Assert
        Assert.Equal(
            $"Could not update Local Service {Published}. {reason} Try again from the Menu.",
            sut.LocalServiceStatus);
        Assert.True(sut.LocalServiceStatusIsError);
        Assert.True(sut.ShowLocalServiceUpdateButton);
        sut.DismissLocalServiceStatus();
        Assert.False(sut.HasLocalServiceStatus);
    }

    [Fact(Timeout = 30000)]
    public async Task ATimeout_IsShownAsFailedAndNeverAsSuccess()
    {
        // Arrange
        var service = await Service(check: false);
        service.ApplyTimeout = TimeSpan.FromMilliseconds(200);
        using var sut = Home(service);
        await service.CheckAsync();
        sut.FlushPendingApply();

        // Act
        sut.RequestLocalServiceUpdate();
        await Finished(sut);

        // Assert
        Assert.True(sut.LocalServiceStatusIsError);
        Assert.Contains("did not finish installing", sut.LocalServiceStatus, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(126, "cancelled or refused")]
    [InlineData(127, "cancelled or refused")]
    [InlineData(1, "fixture snap error")]
    public void DescribeInstallFailure_SaysWhatWentWrong(int exitCode, string expected)
    {
        // Arrange
        const string output = "fixture snap error";

        // Act
        var text = LocalServiceSnapSideload.DescribeInstallFailure(exitCode, output);

        // Assert
        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    private static List<string> Watch(HomeViewModel sut)
    {
        var seen = new List<string>();
        sut.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.LocalServiceStatus))
            {
                seen.Add(sut.LocalServiceStatus);
            }
        };
        return seen;
    }

    private static async Task Finished(HomeViewModel sut)
    {
        while (!sut.LocalServiceUpdateIdle)
        {
            await Task.Delay(10);
            sut.FlushPendingApply();
        }
    }

    private async Task<LocalServiceUpdateService> Service(bool check = true, int failFirstProbes = 0, bool firstInstall = false)
    {
        var failures = failFirstProbes;
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(p => p.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => firstInstall && _running == Old ? null : "https://127.0.0.1:5020");
        play.Setup(p => p.InvalidateHealthCache()).Callback(() => _forgotten++);
        play.Setup(p => p.GetDiscoveredServiceVersionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _running);
        play.Setup(p => p.PeekServiceVersionAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _peeks++)
            .Returns(() => failures-- > 0
                ? Task.FromException<string?>(new TaskCanceledException("probe timed out"))
                : Task.FromResult<string?>(_running));
        var applier = _fixture.GetMock<ILocalServicePackageApplier>();
        applier.Setup(a => a.CanApply(It.IsAny<DesktopUpdatePlatform>())).Returns(!firstInstall);
        applier.Setup(a => a.CanInstall(It.IsAny<DesktopUpdatePlatform>())).Returns(firstInstall);
        applier.Setup(a => a.ApplyAsync(It.IsAny<string>(), It.IsAny<LocalServiceUpdateOffer>(), It.IsAny<CancellationToken>()))
            .Returns((string path, LocalServiceUpdateOffer _, CancellationToken _) =>
            {
                _download = path;
                _applying.TrySetResult();
                return _package.Task;
            });
        var http = _fixture.GetMock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(LocalServiceUpdateService.HttpClientName))
            .Returns(() => new HttpClient(new Catalog()) { BaseAddress = new Uri(ApiBase) });
        var service = new LocalServiceUpdateService(
            http.Object,
            play.Object,
            applier.Object,
            Microsoft.Extensions.Options.Options.Create(new APISettings { HeadlessBaseUrl = ApiBase }),
            NullLogger<LocalServiceUpdateService>.Instance)
        {
            HealthProbeInterval = TimeSpan.FromMilliseconds(10),
        };
        service.ApplyFailed += _failures.Add;
        if (check)
        {
            await service.CheckAsync();
        }

        return service;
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
