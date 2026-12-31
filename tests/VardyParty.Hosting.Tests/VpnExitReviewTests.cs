using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#456: what counts as a new way out, and what is dropped when there is one.</summary>
public sealed class VpnExitChangeEffectTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheServerAtTheFarEndChanging_IsSaidToWhoeverFollowsTheRoute_AndEmptiesTheCookies()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var transport = new VpnClientTransport(connection);
        transport.Use(_fixture.GetMock<IVpnDialer>().Object);
        using var jar = new PlaybackCookieJar(transport);
        var page = new Uri("https://streams.example.test/");
        jar.Container.Add(page, new Cookie("session", "a"));
        var before = connection.ExitGeneration;

        // Act
        transport.NoteExitChanged();

        // Assert
        Assert.Empty(jar.Container.GetCookies(page));
        Assert.Equal(before + 1, connection.ExitGeneration);
    }

    [Fact]
    public void TheBlock_IsSaidBeforeAnythingElseHearsOfTheRoute()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var transport = new VpnClientTransport(connection);
        var said = new List<string>();
        connection.RouteBlocked += () => said.Add("blocked");
        transport.Changed += () => said.Add("changed");

        // Act
        transport.Use(FailClosedDialer.Instance);

        // Assert
        Assert.Equal(["blocked", "changed"], said);
    }

    [Theory]
    [InlineData(true)] // the app started with Use VPN off, so its traffic went direct
    [InlineData(false)] // it started with a saved On: nothing was sent before the first way out
    public void TheFirstWayOut_ForgetsRecentMarks_OnlyWhenTrafficWentDirectBeforeIt(bool startedDirect)
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("vp-outcomes").FullName;
        var connection = new LocalServiceConnection();
        connection.WantsVpn = !startedDirect;
        var history = VardyPartyServiceCollectionExtensions.OutcomesForThisExit(connection, Path.Combine(folder, "o.tsv"));
        const string url = "https://streams.example.test/1";
        history.Record("match", url, "a", "working");
        connection.WantsVpn = true;

        // Act
        connection.NoteExitChanged();

        // Assert
        Assert.Equal(!startedDirect, history.WorkedHereRecently("match", url, "a"));
    }

    [Fact]
    public void AHistoryFirstAskedForAfterTheVpnWasTurnedOn_ForgetsTheMarksTakenWithoutIt()
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("vp-outcomes").FullName;
        var path = Path.Combine(folder, "o.tsv");
        const string url = "https://streams.example.test/1";
        StreamOutcomeHistory.ForFile(path).Record("match", url, "a", "working");
        var connection = new LocalServiceConnection { WantsVpn = false };
        connection.WantsVpn = true;
        connection.NoteExitChanged();

        // Act
        var history = VardyPartyServiceCollectionExtensions.OutcomesForThisExit(connection, path);

        // Assert
        Assert.False(history.WorkedHereRecently("match", url, "a"));
    }

    [Fact]
    public void AnExitsName_DependsOnTheServer_AndHoldsNoKey()
    {
        // Arrange
        var conf = VpnServerFixtures.Conf();
        var sameServer = conf.Replace("PrivateKey = ", "PrivateKey = x", StringComparison.Ordinal) + "\n# a comment\n";
        var otherServer = conf.Replace("Endpoint = ", "Endpoint = 1", StringComparison.Ordinal);

        // Act
        var name = VpnCoordinator.OwnExitName(conf);

        // Assert
        Assert.Equal(name, VpnCoordinator.OwnExitName(sameServer));
        Assert.NotEqual(name, VpnCoordinator.OwnExitName(otherServer));
        Assert.DoesNotContain("PrivateKey", name, StringComparison.Ordinal);
        Assert.True(name.Length < 80);
    }

    [Fact]
    public void TheAppContainer_GivesTheRouteTheConnectionLinksAreStampedFrom()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        using var provider = services.BuildServiceProvider();
        var connection = provider.GetRequiredService<LocalServiceConnection>();
        var route = provider.GetRequiredService<IVpnClientRoute>();
        var switching = provider.GetRequiredService<IStreamSwitchingService>();

        // Act
        route.Use(_fixture.GetMock<IVpnDialer>().Object);

        // Assert
        Assert.Equal(1, connection.ExitGeneration);
        Assert.Equal(1, switching.CurrentExit);
    }
}

public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task TheSameServersTunnel_StoppedInTheBackgroundAndStartedAgain_IsNotANewExit()
    {
        // Arrange
        var rig = await ConnectedRig();
        var before = _connection.ExitGeneration;
        var direct = false;
        rig.Transport.Changed += () => direct |= !rig.Transport.IsActive;

        // Act
        await rig.Sut.SetForegroundAsync(false);
        await rig.Sut.SetForegroundAsync(true);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Sut.ConnectionState == VpnConnectionState.Connected);

        // Assert
        Assert.False(direct);
        Assert.Equal(before, _connection.ExitGeneration);
    }
}
