using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#210: with VPN wanted and nothing installed in the transport, the stream and probe clients must not
/// open a connection at all. A real listener on loopback shows whether anything left.
/// </summary>
public sealed class VpnWantedGuardTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void MustRefuseDirect_OnlyWhenVpnIsWantedAndNothingIsInstalled(bool wants, bool installed, bool expected)
    {
        // Arrange
        // (inline data)

        // Act
        var refuse = PlaybackSourcePolicy.MustRefuseDirect(wants, installed);

        // Assert
        Assert.Equal(expected, refuse);
    }

    [Theory]
    [MemberData(nameof(FirstPartyHttpClientsRoutingTests.FailClosedStreamClients), MemberType = typeof(FirstPartyHttpClientsRoutingTests))]
    public async Task StreamAndProbeClients_WithVpnWantedAndNoRoute_OpenNoConnection(string clientName)
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var services = NewServices(wantsVpn: true);
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

        // Act
        var error = await Record.ExceptionAsync(() => client.GetAsync(Url(listener), CancellationToken.None));

        // Assert
        Assert.IsType<HttpRequestException>(error);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task MediaClient_WithVpnNotWanted_Connects()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var services = NewServices(wantsVpn: false);
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(PlaybackHttpClients.Media);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        var pending = client.GetAsync(Url(listener), cancel.Token);
        using var accepted = await listener.AcceptTcpClientAsync(cancel.Token);

        // Assert
        Assert.True(accepted.Connected);
        cancel.Cancel();
        await Record.ExceptionAsync(() => pending);
    }

    private static string Url(TcpListener listener) =>
        "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/stream.m3u8";

    private ServiceProvider NewServices(bool wantsVpn)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVardyPartyHttpClients();
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.WantsVpn).Returns(wantsVpn);
        services.AddSingleton(vpn.Object);
        return services.BuildServiceProvider();
    }
}
