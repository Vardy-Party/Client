using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#466 end to end: the header stops coming, and the running exit still follows a new server.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AServerSavedAfterTheVersionHeaderStops_IsAppliedToTheRunningExit_AfterAWhile()
    {
        // Arrange — the recommendation is the server in use, with a version; then the API answers without one.
        var rig = await ConnectedRig();
        var time = new FakeTimeProvider();
        var rolledBack = false;
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJson)));
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(new HeaderThenNone(() => rolledBack))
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
            time: time);
        await follower.CheckAsync();
        rolledBack = true;
        time.Advance(VpnServerFollower.RefreshInterval);
        await follower.CheckAsync();
        var startsWhileRecent = rig.TunnelStarts.Count;

        // Act
        time.Advance(VpnServerFollower.RefreshInterval);
        await follower.CheckAsync();
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(1, startsWhileRecent);
        Assert.Equal(Moved, rig.TunnelStarts[1]);
        Assert.Equal(Moved, await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    private sealed class HeaderThenNone(Func<bool> rolledBack) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var without = rolledBack();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "server": "{{(without ? ThereName : HereName)}}" }"""),
            };
            if (!without)
            {
                response.Headers.Add(ChangeVersions.HeaderName, ChangeVersions.VpnBestServer + "=10");
            }

            return Task.FromResult(response);
        }
    }
}
