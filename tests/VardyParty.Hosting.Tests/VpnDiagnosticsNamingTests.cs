using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#480: the server is named after the self-test answered, which can wait on the relay list. A profile
/// switched during that wait must not be followed by the previous profile's diagnostics.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    // ---- unit: the coordinator ----

    [Fact]
    public async Task ASwitchWhileTheServerIsNamed_DropsThatResult_AndRunsAgain()
    {
        // Arrange
        var held = new HeldNaming(_fixture);
        var rig = NewRig(startServer: held.Chooser);
        rig.Carries = _ => true;
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        await rig.Sut.RunDiagnosticsAsync();
        await held.Asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await rig.Sut.SupplyProfileAsync(Moved);

        // Act
        held.Answer.SetResult("server at " + HereAddress);
        await Until(() => rig.Sut.Status.Contains("server at " + ThereAddress, StringComparison.Ordinal));

        // Assert
        Assert.Equal(2, rig.Service.SelfTests);
    }

    // ---- business rule: after a switch, no diagnostics line is about the previous profile ----

    [Fact]
    public async Task AfterASwitch_NoDiagnosticsLine_NamesThePreviousServer()
    {
        // Arrange
        var held = new HeldNaming(_fixture);
        var rig = NewRig(startServer: held.Chooser);
        rig.Carries = _ => true;
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        await rig.Sut.RunDiagnosticsAsync();
        await held.Asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await rig.Sut.SupplyProfileAsync(Moved);
        var lines = new List<string>();
        rig.Sut.Changed += () => { lock (lines) lines.Add(rig.Sut.Status); };

        // Act
        held.Answer.SetResult("server at " + HereAddress);
        await Until(() => rig.Sut.Status.Contains(ThereAddress, StringComparison.Ordinal));

        // Assert
        lock (lines)
            Assert.DoesNotContain(lines, line => line.Contains(HereAddress, StringComparison.Ordinal));
    }

    // ---- e2e: coordinator -> real server naming -> real relay list, which is slow to answer ----

    [Fact]
    public async Task ASwitchWhileTheRelayListIsFetched_ShowsTheNewProfilesServer()
    {
        // Arrange
        var relayList = new HeldRelayList();
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(relayList, disposeHandler: false));
        VpnExitDescriber? describer = null;
        var chooser = new VpnStartServer(
            new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance),
            () => describer!,
            new InMemoryVpnUsePreferencesStore(),
            _activity,
            new VpnServerMemory(),
            new ChangeVersions(),
            NullLogger<VpnStartServer>.Instance);
        var rig = NewRig(startServer: chooser);
        rig.Carries = _ => true;
        using var relays = describer = new VpnExitDescriber(
            factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        await rig.Sut.RunDiagnosticsAsync();
        await relayList.Asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await rig.Sut.SupplyProfileAsync(Moved);
        var lines = new List<string>();
        rig.Sut.Changed += () => { lock (lines) lines.Add(rig.Sut.Status); };

        // Act
        relayList.Answer.SetResult();
        await Until(() => rig.Sut.Status.Contains(ThereName, StringComparison.Ordinal));

        // Assert
        lock (lines)
            Assert.DoesNotContain(lines, line => line.Contains(HereName, StringComparison.Ordinal));
    }

    /// <summary>The first naming waits for <see cref="Answer"/>; later ones answer with the address asked about.</summary>
    private sealed class HeldNaming
    {
        public HeldNaming(IFixture fixture)
        {
            var asked = 0;
            var chooser = fixture.GetMock<IVpnStartServer>();
            chooser.Setup(c => c.DescribeAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns((string? _, string? host, CancellationToken _) =>
                {
                    if (Interlocked.Increment(ref asked) > 1)
                    {
                        return Task.FromResult<string?>("server at " + host);
                    }

                    Asked.SetResult();
                    return Answer.Task;
                });
            Chooser = chooser.Object;
        }

        public IVpnStartServer Chooser { get; }

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldRelayList : HttpMessageHandler
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            await Answer.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RelayListJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
