using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class BestVpnServerApiTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task Get_ReadsTheServerNameFromTheContract()
    {
        // Arrange
        Uri? asked = null;
        var sut = Sut(request =>
        {
            asked = request.RequestUri;
            return Reply(HttpStatusCode.OK, """{ "server": "zz-bbb-wg-002", "measuredAt": "2030-01-02T03:04:05Z" }""");
        });

        // Act
        var server = (await sut.GetAsync(CancellationToken.None)).Server;

        // Assert
        Assert.Equal("zz-bbb-wg-002", server);
        Assert.Equal("https://api.example.test/api/vpn/best-server", asked?.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{ "server": 7 }""")]
    public async Task Get_WithoutAUsableAnswer_IsNull(HttpStatusCode status, string body)
    {
        // Arrange
        var sut = Sut(_ => Reply(status, body));

        // Act
        var server = (await sut.GetAsync(CancellationToken.None)).Server;

        // Assert
        Assert.Null(server);
    }

    [Fact]
    public async Task Get_WhenTheApiCannotBeReached_IsNull()
    {
        // Arrange
        var sut = Sut(_ => throw new HttpRequestException("unreachable"));

        // Act
        var server = (await sut.GetAsync(CancellationToken.None)).Server;

        // Assert
        Assert.Null(server);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{ "server": "zz-bbb-wg-002" }""", false)]
    [InlineData(HttpStatusCode.NotFound, "", false)] // none is set
    [InlineData(HttpStatusCode.OK, "not json", true)]
    [InlineData(HttpStatusCode.OK, """{ "server": 7 }""", true)]
    [InlineData(HttpStatusCode.InternalServerError, "", true)]
    public async Task Get_TellsAFailedReadFromAnAnswer(HttpStatusCode status, string body, bool unread)
    {
        // Arrange
        var sut = Sut(_ => Reply(status, body));

        // Act
        var answer = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.Equal(unread, answer.Unread);
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    [Theory]
    [InlineData(HttpStatusCode.OK, """{ "server": "zz-bbb-wg-002" }""", 20L)]
    [InlineData(HttpStatusCode.NotFound, "", 20L)] // none is set
    [InlineData(HttpStatusCode.OK, "not json", 0L)]
    [InlineData(HttpStatusCode.Unauthorized, "", 0L)]
    public async Task Get_CarriesTheChangeVersion_OfAnAnswerItCouldRead(HttpStatusCode status, string body, long version)
    {
        // Arrange
        var sut = Sut(_ =>
        {
            var reply = Reply(status, body);
            reply.Headers.Add(ChangeVersions.HeaderName, "vpnBestServer=20");
            return reply;
        });

        // Act
        var answer = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.Equal(version, answer.Version);
    }

    private BestVpnServerApi Sut(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(new Handler(answer)) { BaseAddress = new Uri("https://api.example.test/") });
        return new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
