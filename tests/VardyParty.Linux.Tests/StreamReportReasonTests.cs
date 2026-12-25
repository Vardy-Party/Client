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
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

/// <summary>Client#40: "Report stream" asks why, and the reason picked is what reaches the API.</summary>
public sealed class StreamReportReasonTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheReasons_AreTheThreeAgreed()
    {
        // Arrange
        string[] agreed = ["Wrong match", "Keeps buffering", "Doesn't play"];

        // Act
        var all = StreamReportReason.All;

        // Assert
        Assert.Equal(agreed, all);
    }

    [Fact]
    public void ReportStream_OnlyAsks_AndBackClosesTheReasonsBeforeTheMenu()
    {
        // Arrange
        var reported = 0;
        var sut = new PlaybackChromePresenter(reportBadStream: (_, _) => { reported++; return Task.CompletedTask; });
        sut.ToggleMenu();

        // Act
        sut.ToggleReportReasons();
        var asking = sut.IsReportReasonListVisible;
        sut.TryDismissLayer();

        // Assert
        Assert.True(asking);
        Assert.False(sut.IsReportReasonListVisible);
        Assert.True(sut.IsMenuVisible);
        Assert.Equal(0, reported);
    }

    [Theory]
    [InlineData("hide")]
    [InlineData("toggle")]
    [InlineData("report")]
    [InlineData("exit")]
    public async Task ClosingTheMenu_ForgetsThatItWasAsking(string how)
    {
        // Arrange
        var sut = new PlaybackChromePresenter(reportBadStream: (_, _) => Task.CompletedTask);
        sut.ToggleMenu();
        sut.ToggleReportReasons();

        // Act
        if (how == "hide") sut.HideMenu();
        if (how == "toggle") sut.ToggleMenu();
        if (how == "report") await sut.ReportBadStreamAsync(StreamReportReason.WrongMatch);
        if (how == "exit") sut.Exit();

        // Assert
        Assert.False(sut.IsReportReasonListVisible);
    }

    [Theory]
    [InlineData(StreamReportReason.WrongMatch)]
    [InlineData(StreamReportReason.KeepsBuffering)]
    [InlineData(StreamReportReason.DoesntPlay)]
    public async Task ThePickedReason_IsPostedOnTheUserReport(string reason)
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .Create();
        var selection = new SelectionState { CurrentGame = game };
        var api = new CapturingHandler();
        var preferences = _fixture.GetMock<IStreamHealthDataCollectionPreferencesStore>();
        var service = new StreamHealthService(
            new HttpClient(api),
            Options.Create(new APISettings { HeadlessBaseUrl = "https://api.example.com" }),
            preferences.Object,
            NullLogger<StreamHealthService>.Instance);
        var reporter = new StreamHealthReporter(
            service,
            _fixture.GetMock<ISessionIdProvider>().Object,
            selection,
            _fixture.GetMock<IStreamHealthClientEnvironment>().Object);
        var sut = new PlaybackChromePresenter(
            reportBadStream: (r, ct) => reporter.ReportBadStreamAsync("https://streams.example.com/a", null, null, r, ct));

        // Act
        await sut.ReportBadStreamAsync(reason);

        // Assert
        using var body = JsonDocument.Parse(Assert.Single(api.Bodies));
        Assert.Equal("user-report", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(reason, body.RootElement.GetProperty("error").GetString());
    }

    // A status of 0 stands for no connection at all.
    [Theory]
    [InlineData(200, "Stream reported")]
    [InlineData(403, "Report failed")]
    [InlineData(500, "Report failed")]
    [InlineData(0, "Report failed")]
    public async Task ThePlayerSaysReported_OnlyWhenTheApiTookTheReport(int status, string shown)
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .Create();
        var service = new StreamHealthService(
            new HttpClient(new AnsweringHandler(status)),
            Options.Create(new APISettings { HeadlessBaseUrl = "https://api.example.com" }),
            _fixture.GetMock<IStreamHealthDataCollectionPreferencesStore>().Object,
            NullLogger<StreamHealthService>.Instance);
        var reporter = new StreamHealthReporter(
            service,
            _fixture.GetMock<ISessionIdProvider>().Object,
            new SelectionState { CurrentGame = game },
            _fixture.GetMock<IStreamHealthClientEnvironment>().Object);
        var sut = new PlaybackChromePresenter(
            reportBadStream: (r, ct) => reporter.ReportBadStreamAsync("https://streams.example.com/a", null, null, r, ct));

        // Act
        await sut.ReportBadStreamAsync(StreamReportReason.DoesntPlay);

        // Assert
        Assert.Equal(shown, sut.ReportStatusText);
    }

    [Theory]
    [InlineData("VardyParty/Platforms/Android/NativeVideoActivity.cs")]
    [InlineData("VardyParty/Platforms/Windows/WindowsVideoPlayerService.Session.cs")]
    [InlineData("VardyParty.Linux/Pages/LinuxHomePage.PlayerChrome.cs")]
    public void EveryPlayer_BuildsItsMenuFromTheSharedReasons(string file)
    {
        // Arrange
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;

        // Act
        var source = File.ReadAllText(Path.Combine(root!.FullName, file));

        // Assert
        Assert.Contains("foreach (var reason in StreamReportReason.All)", source);
        Assert.Contains("ToggleReportReasons()", source);
    }

    private sealed class AnsweringHandler(int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            status == 0
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("no connection"))
                : Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}