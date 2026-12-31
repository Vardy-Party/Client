using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#456: a device that watches through another device's exit keeps its route while the owner
/// moves to another server, so the server's name is what says the exit changed.
/// </summary>
public class VpnWatchedServerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheOwnersServerChanging_IsSaidOnce()
    {
        // Arrange
        var said = 0;
        var state = new VpnState { WatchedServerChanged = () => said++ };
        state.Adopt();
        state.LastSnapshot = Snapshot("zz-aaa-wg-001");
        state.LastSnapshot = Snapshot("zz-aaa-wg-001");

        // Act
        state.LastSnapshot = Snapshot("zz-bbb-wg-002");
        state.LastSnapshot = Snapshot("zz-bbb-wg-002");

        // Assert
        Assert.Equal(1, said);
    }

    [Fact]
    public void ADeviceThatDoesNotWatch_HearsNothing()
    {
        // Arrange
        var said = 0;
        var state = new VpnState { WatchedServerChanged = () => said++ };
        state.LastSnapshot = Snapshot("zz-aaa-wg-001");

        // Act
        state.LastSnapshot = Snapshot("zz-bbb-wg-002");

        // Assert
        Assert.Equal(0, said);
    }

    private VpnSnapshot Snapshot(string server) =>
        _fixture.Create<VpnSnapshot>() with { ServerLabel = server };
}
