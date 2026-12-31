using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#455: an announced best server is asked for at once, under the same conditions for moving.</summary>
public sealed partial class VpnServerFollowerTests
{
    private readonly ChangeVersions _versions = new();
    private int _asks;

    [Fact]
    public async Task BusinessRule_AnAnnouncedServer_IsAskedForAtOnce()
    {
        // Arrange
        string? recommended = null;
        var sut = Followed(() => (recommended, recommended is null ? 10 : 20));
        await sut.CheckAsync();

        // Act
        recommended = ThereName;
        sut.Announced(20);
        await sut.CheckAsync();

        // Assert
        Assert.Equal([Moved], _switches);
    }

    [Fact]
    public async Task BusinessRule_AnAlreadyReportedVersion_DoesNotAskBeforeThePoll()
    {
        // Arrange
        var sut = Followed(() => (null, 20));
        await sut.CheckAsync();

        // Act
        sut.Announced(20);
        await sut.CheckAsync();

        // Assert
        Assert.Equal(1, _asks);
    }

    [Theory]
    [InlineData(null)] // the hub read timed out
    [InlineData(19L)] // an older copy
    public async Task BusinessRule_AMissingOrOlderServerVersion_IsAskedAgainALimitedNumberOfTimes(long? reported)
    {
        // Arrange
        var sut = Followed(() => (null, reported));
        sut.Announced(20);

        // Act
        for (var check = 0; check < 8; check++)
        {
            await sut.CheckAsync();
            _time.Advance(TimeSpan.FromSeconds(15));
        }

        // Assert (all within the five-minute poll)
        Assert.Equal(1 + ChangeVersions.RetryDelays.Count, _asks);
    }

    [Fact]
    public async Task BusinessRule_AnOlderServerVersion_IsNotAskedAgainBeforeItsDelay()
    {
        // Arrange
        var sut = Followed(() => (null, 19));
        sut.Announced(20);
        await sut.CheckAsync();

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal(1, _asks);
    }

    [Fact]
    public async Task BusinessRule_AnAnnouncedServer_DoesNotMoveWhileSomethingPlays_AndIsAskedForWhenItEnds()
    {
        // Arrange
        string? recommended = null;
        var sut = Followed(() => (recommended, recommended is null ? 10 : 20));
        await sut.CheckAsync();
        var viewing = await _activity.BeginPlayingAsync();
        recommended = ThereName;
        sut.Announced(20);
        await sut.CheckAsync();
        var whilePlaying = _switches.Count;

        // Act
        viewing.Dispose();
        await sut.CheckAsync();

        // Assert
        Assert.Equal(0, whilePlaying);
        Assert.Equal([Moved], _switches);
    }

    [Fact]
    public async Task BusinessRule_AnAnnouncedServer_DoesNotMoveAProfilePickedByHand()
    {
        // Arrange
        var sut = Followed(() => (ThereName, 20));
        _preferences.SaveServerPickedByHand(true);

        // Act
        sut.Announced(20);
        await sut.CheckAsync();

        // Assert
        Assert.Equal(0, _asks);
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task AStartedFollower_AsksAsSoonAsItIsTold_AndAgainAfterTheDelay()
    {
        // Arrange
        using var sut = Followed(() => (null, 19));
        sut.Start();
        await Until(() => Volatile.Read(ref _asks) == 1);

        // Act
        sut.Announced(20);
        await Until(() => Volatile.Read(ref _asks) == 2);
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return Volatile.Read(ref _asks) == 3;
        });

        // Assert
        Assert.Empty(_switches);
    }

    [Theory]
    [InlineData(19L)] // an older copy
    [InlineData(null)] // the hub read timed out
    public async Task BusinessRule_AnOlderAnswerNamingAnotherServer_DoesNotMoveTheTunnel(long? older)
    {
        // Arrange
        (string?, long?) answer = (null, 20);
        var sut = Followed(() => answer);
        await sut.CheckAsync();
        answer = (ThereName, older);
        _time.Advance(VpnServerFollower.RefreshInterval);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal(2, _asks);
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task BusinessRule_WhileAnAnnouncedServerIsStillAskedFor_AnOlderAnswerDoesNotMoveTheTunnel()
    {
        // Arrange
        var sut = Followed(() => (ThereName, 19));
        sut.Announced(20);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task BusinessRule_OnceAskingIsGivenUp_TheAnswerThereIsApplies()
    {
        // Arrange
        var sut = Followed(() => (ThereName, null));
        sut.Announced(20);

        // Act
        for (var check = 0; check < 8; check++)
        {
            await sut.CheckAsync();
            _time.Advance(TimeSpan.FromSeconds(15));
        }

        // Assert
        Assert.Equal([Moved], _switches.Distinct());
    }

    private VpnServerFollower Followed(Func<(string? Server, long? Version)> answer)
    {
        var sut = Sut(recommended: null, _versions);
        _fixture.GetMock<IBestVpnServerApi>()
            .Setup(a => a.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref _asks);
                var (server, version) = answer();
                return new BestVpnServerAnswer(server, version ?? 0);
            });
        return sut;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 500 && !done(); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(done());
    }
}
