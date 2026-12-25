using System.Linq;
using AutoFixture;
using SkiaSharp;
using VardyParty.Catalog;
using VardyParty.HomeUi;
using VardyParty.Kernel;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// From a matched game to the pixels the home page draws: matcher, logo mapping,
/// shipped file and the shared SVG rasteriser.
/// </summary>
public class LeagueLogoEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task MatchedItalianSuperCupGame_ShowsADrawnLogo()
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.League, string.Empty)
            .With(g => g.ApiLeague, string.Empty)
            .Create();
        var fixture = _fixture.Create<BbcFixture>() with
        {
            Home = "Home United",
            Away = "Away City",
            KickoffUtc = DateTime.UtcNow,
            League = "Italian Super Cup",
        };
        var matcher = _fixture.Create<GameMatcher>();
        var locator = new LinuxHomeAssetLocator();
        var loader = new SkiaBadgeImageLoader();

        // Act
        matcher.EnrichGames([game], [fixture], "Italian Super Cup");
        var path = await locator.ResolveLeagueLogoPathAsync(game);
        var png = await loader.LoadLocalBytesAsync(path);

        // Assert
        Assert.EndsWith("supercoppa-italiana.svg", path);
        Assert.NotNull(png);
        using var bitmap = SKBitmap.Decode(png);
        var colours = bitmap.Pixels.Where(p => p.Alpha > 0).Select(p => (uint)p).Distinct().Count();
        Assert.True(colours > 2, $"Expected a drawn logo, got {colours} colours");
    }
}
