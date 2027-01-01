using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>Which streams the session has moved on from with nothing of them left in the player (Client#517).</summary>
public class AbandonedStreamTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (PlaybackSessionController Session, string Url) Attached()
    {
        var url = $"https://cdn.example.test/{_fixture.Create<string>()}/index.m3u8";
        var session = new PlaybackSessionController { HealthyStreamCountProvider = () => 2 };
        session.BeginAttach(url);
        return (session, url);
    }

    private static void CannotReachTheCdn(PlaybackSessionController session)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var command = PlaybackCommand.FromEffects(session.Handle(
                MediaEngineEvent.Error(session.Snapshot.AttachGeneration, PlaybackCloseReasons.CdnUnreachable)));
            if (command.SwitchPoolToNext || command.CloseSession)
                return;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnforcedAttach_OfTheAddressHeld_IsOnlyTakenOnceItIsAbandoned(bool abandoned)
    {
        // Arrange
        var (session, url) = Attached();
        if (abandoned)
            CannotReachTheCdn(session);
        else
            session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));

        // Act
        var effect = Assert.Single(session.BeginAttach(url));

        // Assert
        Assert.Equal(abandoned ? PlaybackEffectKind.Attach : PlaybackEffectKind.None, effect.Kind);
    }

    [Fact]
    public void AStreamStillLoading_IsNotAbandoned()
    {
        // Arrange
        var (session, url) = Attached();

        // Act
        var abandoned = session.HasAbandoned(url);

        // Assert
        Assert.False(abandoned);
    }

    [Fact]
    public void AStreamLeftAsCdnUnreachable_IsAbandonedUntilTheNextAttach()
    {
        // Arrange
        var (session, url) = Attached();
        CannotReachTheCdn(session);
        var left = session.HasAbandoned(url);

        // Act
        session.BeginAttach(url, force: true);

        // Assert
        Assert.True(left);
        Assert.False(session.HasAbandoned(url));
    }
}
