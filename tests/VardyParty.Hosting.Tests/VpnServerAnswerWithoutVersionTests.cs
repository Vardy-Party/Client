using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#466 business rules: an older or header-less answer is ignored only for a while.</summary>
public sealed partial class VpnServerFollowerTests
{
    [Theory]
    [InlineData(false)] // no version header
    [InlineData(true)] // an older version
    public async Task AnOlderAnswer_DoesNotMoveTheTunnel_WhileTheVersionSeenIsRecent(bool hasVersion)
    {
        // Arrange — the last poll before the window ends.
        var seen = SeenVersion(out var versions);
        var sut = Sut(recommended: null, versions);
        Answers(new BestVpnServerAnswer(ThereName, hasVersion ? seen - 1 : 0));
        await sut.CheckAsync();

        // Act
        _time.Advance(VpnServerFollower.OlderAnswerIgnoredFor - TimeSpan.FromSeconds(1));
        await sut.CheckAsync();

        // Assert
        Assert.Empty(_switches);
    }

    [Theory]
    [InlineData(false)] // no version header
    [InlineData(true)] // an older version
    public async Task AnOlderAnswer_Applies_OnceTheVersionSeenIsOldEnough(bool hasVersion)
    {
        // Arrange
        var seen = SeenVersion(out var versions);
        var sut = Sut(recommended: null, versions);
        Answers(new BestVpnServerAnswer(ThereName, hasVersion ? seen - 1 : 0));
        await sut.CheckAsync();

        // Act — the second regular poll after the version was seen.
        _time.Advance(VpnServerFollower.RefreshInterval + VpnServerFollower.RefreshInterval);
        await sut.CheckAsync();

        // Assert
        Assert.Equal([Moved], _switches);
    }

    [Fact]
    public async Task ARequestWithNoAnswer_KeepsTheRecommendation_HoweverOldItsVersionIs()
    {
        // Arrange — a move is held back, then the API cannot be reached.
        var sut = Sut(recommended: null, new ChangeVersions(_time));
        Answers(new BestVpnServerAnswer(ThereName, _fixture.Create<int>() + 1));
        var viewing = await _activity.BeginPlayingAsync();
        await sut.CheckAsync();
        Answers(BestVpnServerAnswer.NotRead);
        _time.Advance(VpnServerFollower.OlderAnswerIgnoredFor);
        await sut.CheckAsync();

        // Act
        viewing.Dispose();
        await sut.CheckAsync();

        // Assert
        Assert.Equal([Moved], _switches);
    }

    private long SeenVersion(out ChangeVersions versions)
    {
        var seen = _fixture.Create<int>() + 2L;
        versions = new ChangeVersions(_time);
        versions.Report(new Dictionary<string, long> { [ChangeVersions.VpnBestServer] = seen });
        return seen;
    }

    private void Answers(BestVpnServerAnswer answer) =>
        _fixture.GetMock<IBestVpnServerApi>()
            .Setup(a => a.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);
}

/// <summary>Client#466 unit: how long ago the newest version was first seen.</summary>
public sealed class ChangeVersionsAgeTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void AVersionReportedAgain_CountsFromWhenItWasFirstSeen()
    {
        // Arrange
        var window = TimeSpan.FromMinutes(_fixture.Create<byte>() + 2);
        var version = _fixture.Create<int>() + 1L;
        var sut = new ChangeVersions(_time);
        sut.Report(Seen(version));
        _time.Advance(window - TimeSpan.FromMinutes(1));
        sut.Report(Seen(version));
        var before = sut.IsOlderThanRecent(ChangeVersions.VpnBestServer, 0, window);

        // Act
        _time.Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.True(before);
        Assert.False(sut.IsOlderThanRecent(ChangeVersions.VpnBestServer, 0, window));
    }

    [Fact]
    public void ANewerVersion_StartsTheTimeAgain()
    {
        // Arrange
        var window = TimeSpan.FromMinutes(_fixture.Create<byte>() + 1);
        var version = _fixture.Create<int>() + 1L;
        var sut = new ChangeVersions(_time);
        sut.Report(Seen(version));
        _time.Advance(window);

        // Act
        sut.Report(Seen(version + 1));

        // Assert
        Assert.True(sut.IsOlderThanRecent(ChangeVersions.VpnBestServer, version, window));
        Assert.False(sut.IsOlderThanRecent(ChangeVersions.VpnBestServer, version + 1, window));
    }

    [Fact]
    public void WithNothingSeen_NoAnswerIsOlder()
    {
        // Arrange
        var sut = new ChangeVersions(_time);

        // Act
        var older = sut.IsOlderThanRecent(ChangeVersions.VpnBestServer, 0, _fixture.Create<TimeSpan>());

        // Assert
        Assert.False(older);
    }

    private static Dictionary<string, long> Seen(long version) => new() { [ChangeVersions.VpnBestServer] = version };
}
