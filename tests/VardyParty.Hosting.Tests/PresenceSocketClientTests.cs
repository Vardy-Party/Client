using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class PresenceSocketClientTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void SocketUri_IsTheApiOverWebSocket_WithThisRunsDeviceId()
    {
        // Arrange
        var device = _fixture.Create<Guid>();

        // Act
        var uri = PresenceSocketClient.SocketUri("https://api.example.com/", device);

        // Assert
        Assert.Equal($"wss://api.example.com/presence/socket?device={device:N}", uri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not a url")]
    public void SocketUri_WithoutAnApi_IsNull(string? baseUrl)
    {
        // Arrange
        var device = _fixture.Create<Guid>();

        // Act
        var uri = PresenceSocketClient.SocketUri(baseUrl, device);

        // Assert
        Assert.Null(uri);
    }

    [Fact]
    public async Task StoppingTheClient_SaysStop_AndDisposesEachSocketOnce()
    {
        // Arrange
        var socket = new CountingSocket();
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(_fixture.Create<string>());
        var sharing = new StreamHealthDataCollectionPreference(
            new InMemoryStreamHealthDataCollectionPreferencesStore());
        sharing.SetEnabled(true);
        using var session = new PresenceSession(sharing);
        var sut = new PresenceSocketClient(
            session,
            tokens.Object,
            (_, _, _) => Task.FromResult<WebSocket>(socket),
            PresenceSocketClient.SocketUri("https://api.example.com", Guid.NewGuid()),
            _fixture.Create<ILogger<PresenceSocketClient>>());
        session.SetSignedIn(true);
        session.PlayerShown("a|b|c");
        session.PictureConfirmed();
        sut.Start();
        await socket.FirstSend.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await sut.DisposeAsync();

        // Assert
        Assert.Equal(PresenceProtocol.Stop, socket.Sent[^1]);
        Assert.Equal(1, socket.Disposals);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"nickname":"Pip"}""", NicknameOutcome.Ok, "Pip")]
    [InlineData(HttpStatusCode.OK, """{"nickname":null}""", NicknameOutcome.Ok, null)]
    [InlineData(HttpStatusCode.Conflict, """{"code":"taken"}""", NicknameOutcome.Taken, null)]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"invalid","error":"Too long"}""", NicknameOutcome.Invalid, null)]
    [InlineData(HttpStatusCode.InternalServerError, "oops", NicknameOutcome.Failed, null)]
    public async Task NicknameAnswers_AreRead(
        HttpStatusCode status, string body, NicknameOutcome outcome, string? nickname)
    {
        // Arrange
        using var client = new HttpClient(new Answer(status, body))
        {
            BaseAddress = new Uri("https://api.example.com/"),
        };
        var sut = new NicknameService(client, _fixture.Create<ILogger<NicknameService>>());

        // Act
        var result = await sut.SetAsync("Pip");

        // Assert
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(nickname, result.Nickname);
    }

    [Theory]
    [InlineData("Pip", "PUT")]
    [InlineData("  ", "DELETE")]
    public async Task ABlankNickname_ReleasesTheName(string typed, string method)
    {
        // Arrange
        var handler = new Answer(HttpStatusCode.OK, """{"nickname":null}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.com/") };
        var sut = new NicknameService(client, _fixture.Create<ILogger<NicknameService>>());

        // Act
        await sut.SetAsync(typed);

        // Assert
        Assert.Equal(method, handler.Method);
    }

    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Method { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method.Method;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    /// <summary>Stays open until closed; counts how often it is disposed.</summary>
    private sealed class CountingSocket : WebSocket
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Sent { get; } = [];
        public TaskCompletionSource FirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override void Abort() => _closed.TrySetResult();

        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            CloseOutputAsync(status, description, token);

        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
        {
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public override void Dispose() => Disposals++;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken token)
        {
            await _closed.Task.WaitAsync(token);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
        {
            Sent.Add(Encoding.UTF8.GetString(buffer));
            FirstSend.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
