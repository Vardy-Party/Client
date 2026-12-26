using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>Business rules of Client#378.</summary>
public sealed class PresenceSessionTests : IDisposable
{
    private const string Match = "harbour league|northbridge rovers|eastvale athletic";
    private const string OtherMatch = "harbour league|westmoor town|southgate city";

    private readonly FakeTimeProvider _time = new();
    private readonly StreamHealthDataCollectionPreference _sharing =
        new(new InMemoryStreamHealthDataCollectionPreferencesStore());
    private readonly PresenceSession _sut;
    private readonly List<PresenceTarget> _targets = [];

    public PresenceSessionTests()
    {
        _sharing.SetEnabled(true);
        _sut = new PresenceSession(_sharing, new PresenceNoticeFeed(time: _time), _time);
        _sut.TargetChanged += () => _targets.Add(_sut.Target);
        _sut.SetSignedIn(true);
    }

    public void Dispose() => _sut.Dispose();

    private void Watching()
    {
        _sut.PlayerShown(Match);
        _sut.PictureConfirmed();
        _targets.Clear();
    }

    [Fact]
    public void SignedOut_DoesNotConnect()
    {
        // Arrange
        Watching();

        // Act
        _sut.SetSignedIn(false);

        // Assert
        Assert.Equal(new PresenceTarget(false, null), _sut.Target);
    }

    [Fact]
    public void TheMatchIsWatched_FromTheFirstPicture_NotWhileStreamsAreTried()
    {
        // Arrange
        _sut.PlayerShown(Match);
        var whileTrying = _sut.Target.Match;

        // Act
        _sut.PictureConfirmed();

        // Assert
        Assert.Null(whileTrying);
        Assert.Equal(Match, _sut.Target.Match);
    }

    [Fact]
    public void SwitchingStreams_ChangesNothing()
    {
        // Arrange
        Watching();

        // Act
        _sut.PictureConfirmed();

        // Assert
        Assert.Empty(_targets);
    }

    [Fact]
    public void ClosingThePlayer_Stops_AfterFiveSeconds()
    {
        // Arrange
        Watching();
        _sut.PlayerClosed();
        _time.Advance(TimeSpan.FromSeconds(4));
        var before = _sut.Target.Match;

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(Match, before);
        Assert.Null(_sut.Target.Match);
    }

    [Fact]
    public void ReopeningTheSameMatchWithinFiveSeconds_SaysNothing()
    {
        // Arrange
        Watching();
        _sut.PlayerClosed();
        _time.Advance(TimeSpan.FromSeconds(3));

        // Act
        _sut.PlayerShown(Match);
        _time.Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Empty(_targets);
        Assert.Equal(Match, _sut.Target.Match);
    }

    [Fact]
    public void OpeningAnotherMatch_StopsTheFirstAtOnce()
    {
        // Arrange
        Watching();
        _sut.PlayerClosed();

        // Act
        _sut.PlayerShown(OtherMatch);

        // Assert
        Assert.Null(_sut.Target.Match);
    }

    [Fact]
    public void BackgroundWhileStillPlaying_Stops_AfterThirtySeconds()
    {
        // Arrange
        Watching();
        _sut.SetForeground(false);
        _time.Advance(TimeSpan.FromSeconds(29));
        var before = _sut.Target;

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(new PresenceTarget(true, Match), before);
        Assert.Equal(new PresenceTarget(false, null), _sut.Target);
    }

    [Fact]
    public void ComingBackToAStillPlayingMatch_WatchesItAgain()
    {
        // Arrange
        Watching();
        _sut.SetForeground(false);
        _time.Advance(TimeSpan.FromSeconds(31));

        // Act
        _sut.SetForeground(true);

        // Assert
        Assert.Equal(new PresenceTarget(true, Match), _sut.Target);
    }

    [Fact]
    public void APlayerClosedByBackgrounding_IsStillGivenThirtySeconds()
    {
        // Arrange
        Watching();
        _sut.PlayerClosed();
        _sut.SetForeground(false);

        // Act
        _time.Advance(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(Match, _sut.Target.Match);
    }

    [Fact]
    public void ComingBackAfterThePlayerClosed_Stops()
    {
        // Arrange
        Watching();
        _sut.PlayerClosed();
        _sut.SetForeground(false);
        _time.Advance(TimeSpan.FromSeconds(10));

        // Act
        _sut.SetForeground(true);

        // Assert
        Assert.Null(_sut.Target.Match);
    }

    [Fact]
    public void SharingOff_ConnectsButNeverReportsAMatch()
    {
        // Arrange
        _sharing.SetEnabled(false);

        // Act
        _sut.PlayerShown(Match);
        _sut.PictureConfirmed();

        // Assert
        Assert.Equal(new PresenceTarget(true, null), _sut.Target);
        Assert.DoesNotContain(_targets, t => t.Match is not null);
    }

    [Fact]
    public void TurningSharingOffWhileWatching_Stops()
    {
        // Arrange
        Watching();

        // Act
        _sharing.SetEnabled(false);

        // Assert
        Assert.Equal([new PresenceTarget(true, null)], _targets);
    }

    [Fact]
    public void APlayerShownAgainAfterThePickWasCleared_KeepsItsMatch()
    {
        // Arrange
        Watching();

        // Act
        _sut.PlayerShown(null);

        // Assert
        Assert.Equal(Match, _sut.Target.Match);
    }

    [Fact]
    public void AJoinForTheMatchBeingWatched_IsANotice()
    {
        // Arrange
        Watching();

        // Act
        _sut.Receive(new PresenceChangeMessage(true, Match, "Pip"));

        // Assert
        Assert.Equal("Pip joined", _sut.Notices.Current);
    }

    [Fact]
    public void AJoinForAnotherMatch_IsNotShown()
    {
        // Arrange
        Watching();

        // Act
        _sut.Receive(new PresenceChangeMessage(true, OtherMatch, "Pip"));

        // Assert
        Assert.Null(_sut.Notices.Current);
    }

    [Fact]
    public void ALostConnection_EmptiesTheTiles_WithoutANotice()
    {
        // Arrange
        Watching();
        _sut.Receive(new PresenceRosterMessage(
            new Dictionary<string, IReadOnlyList<string?>> { [Match] = ["Marlowe"] }));

        // Act
        _sut.Disconnected();

        // Assert
        Assert.Empty(_sut.WatchersOf(Match));
        Assert.Null(_sut.Notices.Current);
    }
}
