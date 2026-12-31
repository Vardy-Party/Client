using System.Linq;
using AutoFixture;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>Client#505: the places kept for the channels of the last game searched.</summary>
public class ListedChannelOrderTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly (string League, string Home, string Away) _game;
    private readonly ListedChannelOrder _order = new();

    public ListedChannelOrderTests()
    {
        _game = (_fixture.Create<string>(), _fixture.Create<string>(), _fixture.Create<string>());
        _order.Begin(_game, 0);
    }

    [Fact]
    public void EveryRowOfAChannel_GetsTheChannelsPlace()
    {
        // Arrange
        var (first, second, third) = (Row(), Row(), Row());
        List(first, second, third);
        _order.Begin(_game, 1);

        // Act
        _order.Note([first, third]);

        // Assert
        Assert.True(_order.PlaceOf([third]).CompareTo(_order.PlaceOf([second])) < 0);
    }

    [Fact]
    public void TheVisibleRow_IsAheadOfARowItHid()
    {
        // Arrange
        var (visible, spare) = (Row(), Row());

        // Act
        _order.Note([visible, spare]);
        _order.Begin(_game, 1);
        _order.Note([spare]);

        // Assert
        Assert.True(_order.PlaceOf([visible]).CompareTo(_order.PlaceOf([spare])) < 0);
    }

    [Fact]
    public void ARowPromotedOverTheOneItHidBehind_IsThenAhead()
    {
        // Arrange
        var (failed, promoted) = (Row(), Row());
        _order.Note([failed, promoted]);

        // Act
        _order.Note([promoted, failed]);

        // Assert
        Assert.True(_order.PlaceOf([promoted]).CompareTo(_order.PlaceOf([failed])) < 0);
    }

    private void List(params StreamModel[] channels)
    {
        foreach (var channel in channels)
            _order.Note([channel]);
    }

    private StreamModel Row() => _fixture.Build<StreamModel>()
        .With(s => s.Url, $"https://streams.example.test/{_fixture.Create<string>()}")
        .Without(s => s.PlayerStream)
        .Create();
}
