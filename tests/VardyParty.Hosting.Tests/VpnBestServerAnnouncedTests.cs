using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using VardyParty.Ports;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#455 end to end: an announced server moves the running exit without waiting for the poll.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AnAnnouncedServer_IsAppliedToTheRunningExit_AtOnce()
    {
        // Arrange
        var rig = await ConnectedRig();
        var versions = new ChangeVersions();
        var saved = false;
        var asks = 0;
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJson)));
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(new Recommendation(() => Volatile.Read(ref saved), () => Interlocked.Increment(ref asks)))
            {
                BaseAddress = new Uri("https://api.example.test/"),
            });
        using var follower = new VpnServerFollower(
            new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance),
            new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance),
            rig.Sut,
            rig.Profiles,
            new InMemoryVpnUsePreferencesStore(),
            _activity,
            NullLogger<VpnServerFollower>.Instance,
            versions: versions);
        follower.Start();
        await Until(() => Volatile.Read(ref asks) == 1);

        // Act
        Volatile.Write(ref saved, true);
        follower.Announced(20);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(Moved, rig.TunnelStarts[1]);
        Assert.Equal(Moved, await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    private sealed class Recommendation(Func<bool> saved, Action asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSaved = saved();
            var response = new HttpResponseMessage(isSaved ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent(isSaved ? $$"""{ "server": "{{ThereName}}" }""" : string.Empty),
            };
            response.Headers.Add(ChangeVersions.HeaderName, isSaved ? "vpnBestServer=20" : "vpnBestServer=10");
            asked();
            return Task.FromResult(response);
        }
    }
}
