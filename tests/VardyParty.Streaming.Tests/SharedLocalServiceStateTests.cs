using System;
using AutoFixture;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Unit tier for the app-wide LocalService state every <see cref="LocalLanPlayService"/> instance
/// reads (through <see cref="V2HarvestHub"/>): one identity, one endpoint cache, one trust-reset count.
/// </summary>
public sealed class SharedLocalServiceStateTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan Backoff = TimeSpan.FromSeconds(1);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private SharedLocalServiceState NewState() => new(Ttl, Backoff);

    private string Url() => $"https://192.168.1.{_fixture.Create<byte>()}:5020";

    [Fact]
    public void Identity_IsTheEndpointTheInstanceAndTheEpoch()
    {
        // Arrange
        var url = Url();
        var state = NewState();
        state.Endpoints.Remember(url, DateTimeOffset.UtcNow);
        state.NoteAccepted("  machine-a ");

        // Act
        var identity = state.Identity;

        // Assert
        Assert.Equal($"{url}|machine-a|0", identity);
    }

    [Fact]
    public void Identity_WithNoAdvertisedInstance_IsEndpointAndEpochOnly_AndItIsStillComparable()
    {
        // Arrange - an older LocalService advertises no instance id: documented, not invented.
        var url = Url();
        var state = NewState();
        state.Endpoints.Remember(url, DateTimeOffset.UtcNow);
        state.NoteAccepted(null);
        var before = state.Identity;

        // Act
        state.NoteAccepted("   ");
        var blank = state.Identity;
        state.Moved(url, DateTimeOffset.UtcNow);
        var afterLoss = state.Identity;

        // Assert
        Assert.Equal($"{url}||0", before);
        Assert.Equal(before, blank);
        Assert.NotEqual(before, afterLoss);
    }

    [Fact]
    public void NoteAccepted_AnotherInstance_ChangesTheIdentity_TheSameInstanceDoesNot()
    {
        // Arrange
        var state = NewState();
        state.Endpoints.Remember(Url(), DateTimeOffset.UtcNow);
        state.NoteAccepted("machine-a");
        var first = state.Identity;

        // Act
        state.NoteAccepted("machine-a");
        var same = state.Identity;
        state.NoteAccepted("machine-b");
        var other = state.Identity;

        // Assert
        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
    }

    [Fact]
    public void Forget_DropsTheEndpointForEveryReader_AndMovesTheEpoch()
    {
        // Arrange
        var state = NewState();
        state.Endpoints.Remember(Url(), DateTimeOffset.UtcNow);
        var before = state.Identity;

        // Act
        state.Forget();

        // Assert
        Assert.Null(state.Endpoints.LastGood);
        Assert.NotEqual(before, state.Identity);
        Assert.EndsWith("|1", state.Identity, StringComparison.Ordinal);
    }

    [Fact]
    public void Moved_RemembersTheNewEndpoint_AndMovesTheEpoch()
    {
        // Arrange
        var state = NewState();
        state.Endpoints.Remember(Url(), DateTimeOffset.UtcNow);
        var moved = Url();

        // Act
        state.Moved(moved, DateTimeOffset.UtcNow);

        // Assert
        Assert.Equal(moved, state.Endpoints.LastGood);
        Assert.Equal($"{moved}||1", state.Identity);
    }

    [Fact]
    public void ObserveTrustResets_ReportsEachResetExactlyOnce_AcrossAllCallers()
    {
        // Arrange
        var state = NewState();
        state.RegisterTrustResetBaseline(0);

        // Act
        var noReset = state.ObserveTrustResets(0);
        var firstCaller = state.ObserveTrustResets(1);
        var secondCaller = state.ObserveTrustResets(1);
        var nextReset = state.ObserveTrustResets(2);

        // Assert
        Assert.False(noReset);
        Assert.True(firstCaller);
        Assert.False(secondCaller);
        Assert.True(nextReset);
    }

    [Fact]
    public void RegisterTrustResetBaseline_OnlyTheFirstInstanceSetsIt_ALaterInstanceCannotHideAReset()
    {
        // Arrange
        var state = NewState();
        state.RegisterTrustResetBaseline(0);

        // Act - an instance built after a reset registers the new count; it must not swallow the reset.
        state.RegisterTrustResetBaseline(1);
        var seen = state.ObserveTrustResets(1);

        // Assert
        Assert.True(seen);
    }
}
