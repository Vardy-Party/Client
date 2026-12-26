using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Two presence clients, real sockets, a fake hub.</summary>
public sealed class PresenceEndToEndTests : IAsyncDisposable
{
    private const string Match = "harbour league|northbridge rovers|eastvale athletic";

    private readonly FakePresenceServer _server = new();
    private readonly HttpMessageInvoker _invoker = new(new SocketsHttpHandler());
    private readonly List<Viewer> _viewers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var viewer in _viewers)
        {
            await viewer.DisposeAsync();
        }

        await _server.DisposeAsync();
        _invoker.Dispose();
    }

    [Fact]
    public async Task TwoViewers_SeeEachOther_AndAreToldAboutJoinAndLeave()
    {
        // Arrange
        _server.Nicknames["pip-token"] = "Pip";
        _server.Nicknames["marlowe-token"] = "Marlowe";
        var pip = Join("pip-token");
        pip.Watch(Match);
        await Until(() => _server.Received.Contains($"pip-token:{PresenceProtocol.Watch(Match)}"));
        var marlowe = Join("marlowe-token");
        await Until(() => marlowe.Session.WatchersOf(Match).Contains("Pip"));

        // Act
        marlowe.Watch(Match);
        await Until(() => pip.Session.Notices.Current == "Marlowe joined");
        // The hub sends the join before the roster that lists the newcomer.
        await Until(() => pip.Session.WatchersOf(Match).Contains("Marlowe"));
        var tile = PresenceWording.Watchers(pip.Session.WatchersOf(Match));
        pip.Session.Notices.Clear();
        marlowe.Session.SetSignedIn(false);
        await Until(() => pip.Session.Notices.Current == "Marlowe stopped watching");

        // Assert
        Assert.Equal("Marlowe", tile.Names);
        await Until(() => pip.Session.WatchersOf(Match).Count == 0);
    }

    [Fact]
    public async Task AViewerWithSharingOff_SeesOthers_ButIsNeverListed()
    {
        // Arrange
        _server.Nicknames["pip-token"] = "Pip";
        var pip = Join("pip-token");
        pip.Watch(Match);
        var quiet = Join("quiet-token", sharing: false);

        // Act
        quiet.Watch(Match);
        await Until(() => quiet.Session.WatchersOf(Match).Contains("Pip"));
        await Until(() => _server.Received.Any(m => m.StartsWith("quiet-token:")));

        // Assert
        Assert.All(_server.Received.Where(m => m.StartsWith("quiet-token:")),
            m => Assert.Equal("quiet-token:" + PresenceProtocol.Stop, m));
        Assert.Empty(pip.Session.WatchersOf(Match));
        Assert.Null(pip.Session.Notices.Current);
    }

    [Fact]
    public async Task TurningSharingOffWhileWatching_RemovesTheViewer_OnTheSameSocket()
    {
        // Arrange
        var pip = Join("pip-token");
        pip.Watch(Match);
        var marlowe = Join("marlowe-token");
        await Until(() => marlowe.Session.WatchersOf(Match).Count == 1);

        // Act
        pip.Sharing.SetEnabled(false);
        await Until(() => marlowe.Session.WatchersOf(Match).Count == 0);

        // Assert
        Assert.Equal("pip-token:" + PresenceProtocol.Stop, _server.Received.Last(m => m.StartsWith("pip-token:")));
    }

    [Fact]
    public async Task ADroppedConnection_Reconnects_AndSaysWhereItIsAgain()
    {
        // Arrange
        var pip = Join("pip-token");
        pip.Watch(Match);
        var watch = $"pip-token:{PresenceProtocol.Watch(Match)}";
        await Until(() => _server.Received.Count(m => m == watch) == 1);

        // Act
        _server.DropAll();
        await Until(() => _server.Received.Count(m => m == watch) == 2);

        // Assert
        Assert.Null(pip.Session.Notices.Current);
    }

    private Viewer Join(string token, bool sharing = true)
    {
        var viewer = new Viewer(_server.BaseUrl, _invoker, token, sharing);
        _viewers.Add(viewer);
        return viewer;
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the other viewer");
            await Task.Delay(20);
        }
    }

    private sealed class Viewer : IAsyncDisposable
    {
        private readonly PresenceSocketClient _client;

        public Viewer(string baseUrl, HttpMessageInvoker invoker, string token, bool sharing)
        {
            var fixture = AutoMoqFixture.Create();
            var tokens = fixture.GetMock<IAuthTokenProvider>();
            tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .ReturnsAsync(token);
            Sharing = new StreamHealthDataCollectionPreference(
                new InMemoryStreamHealthDataCollectionPreferencesStore());
            Sharing.SetEnabled(sharing);
            Session = new PresenceSession(Sharing);
            _client = new PresenceSocketClient(
                Session,
                tokens.Object,
                (uri, bearer, ct) => PresenceServiceCollectionExtensions.ConnectAsync(invoker, uri, bearer, ct),
                PresenceSocketClient.SocketUri(baseUrl, Guid.NewGuid()),
                fixture.Create<ILogger<PresenceSocketClient>>());
            _client.Start();
            Session.SetSignedIn(true);
        }

        public PresenceSession Session { get; }

        public StreamHealthDataCollectionPreference Sharing { get; }

        public void Watch(string match)
        {
            Session.PlayerShown(match);
            Session.PictureConfirmed();
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            Session.Dispose();
        }
    }
}
