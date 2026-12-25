using AutoFixture;
using VardyParty.Kernel;
using Xunit;
using VardyParty.Catalog;
using VardyParty.TestSupport;

namespace VardyParty.Catalog.Tests
{
    public class LeagueLogoMapperTests
    {
        private readonly IFixture _fixture = AutoMoqFixture.Create();

        [Theory]
        [InlineData("League Alpha")]
        [InlineData("Unknown League")]
        [InlineData("")]
        public void GetLogoForLeague_UnknownLeague_ReturnsEmpty(string league)
        {
            // Arrange
            var game = _fixture.Build<Game>()
                .With(g => g.League, league)
                .With(g => g.BBCLeague, string.Empty)
                .Create();

            // Act
            var path = LeagueLogoMapper.GetLogoForLeague(game);

            // Assert
            Assert.True(string.IsNullOrEmpty(path));
        }

        [Fact]
        public void GetLogoForLeague_UsesTheResolvedLeague_NotTheRawBbcName()
        {
            // BBC calls it something unmapped; the reconciled league is a known competition.
            var game = _fixture.Build<Game>()
                .With(g => g.League, "Unknown League")
                .With(g => g.BBCLeague, "Unmapped BBC Label")
                .Create();
            game.ResolveLeague("UEFA Champions League");

            var path = LeagueLogoMapper.GetLogoForLeague(game);

            var expected = _fixture.Build<Game>()
                .With(g => g.League, "UEFA Champions League")
                .With(g => g.BBCLeague, string.Empty)
                .Create();
            Assert.Equal(LeagueLogoMapper.GetLogoForLeague(expected), path);
            Assert.False(string.IsNullOrEmpty(path));
        }

        [Theory]
        [InlineData("League Alpha")]
        [InlineData("Unknown League")]
        [InlineData("")]
        public void GetLogoForLeague_UnknownBbcLeague_ReturnsEmpty(string league)
        {
            // Arrange
            var game = _fixture.Build<Game>()
                .With(g => g.League, string.Empty)
                .With(g => g.BBCLeague, league)
                .Create();

            // Act
            var path = LeagueLogoMapper.GetLogoForLeague(game);

            // Assert
            Assert.True(string.IsNullOrEmpty(path));
        }

        [Theory]
        [InlineData("UEFA Nations League", "/images/leagues/uefa-nations-league.png")]
        [InlineData("Concacaf Nations League", "/images/leagues/concacaf-nations-league-2026.svg")]
        [InlineData("CONCACAF Nations League", "/images/leagues/concacaf-nations-league-2026.svg")]
        [InlineData("UEFA Champions League", "/images/leagues/uefa-champions-league-logo-brandlogos.net_iyyz8y0dw.svg")]
        [InlineData("Brazilian Cup", "/images/leagues/Copa_do_Brasil_logo_2018.svg")]
        [InlineData("Brazil Cup", "/images/leagues/Copa_do_Brasil_logo_2018.svg")]
        [InlineData("Copa do Brasil", "/images/leagues/Copa_do_Brasil_logo_2018.svg")]
        [InlineData("Copa Brasil", "/images/leagues/Copa_do_Brasil_logo_2018.svg")]
        [InlineData("Copa del Rey", "/images/leagues/copa-del-rey-logo-brandlogos.net_m45f1l7mv.svg")]
        [InlineData("Slovak Nike League", "/images/leagues/nike-liga.svg")]
        [InlineData("Niké Liga", "/images/leagues/nike-liga.svg")]
        [InlineData("Nike Liga", "/images/leagues/nike-liga.svg")]
        public void GetLogoForLeague_NationsAndChampionsLeagues_ReturnsExpectedPath(string league, string expected)
        {
            var game = _fixture.Build<Game>()
                .With(g => g.League, league)
                .With(g => g.BBCLeague, string.Empty)
                .Create();

            var path = LeagueLogoMapper.GetLogoForLeague(game);

            Assert.Equal(expected, path);
        }

        [Fact]
        public void GetLogoForLeague_BareNationsLeague_ReturnsEmpty()
        {
            var game = _fixture.Build<Game>()
                .With(g => g.League, "Nations League")
                .With(g => g.BBCLeague, string.Empty)
                .Create();

            var path = LeagueLogoMapper.GetLogoForLeague(game);

            Assert.True(string.IsNullOrEmpty(path));
        }

        [Theory]
        [InlineData("Italian Super Cup")]
        [InlineData("italian super cup")]
        [InlineData("Supercoppa Italiana")]
        public void GetLogoForLeague_ItalianSuperCup_ReturnsItsOwnLogo(string league)
        {
            // Arrange
            var game = _fixture.Build<Game>()
                .With(g => g.League, league)
                .With(g => g.BBCLeague, string.Empty)
                .Create();

            // Act
            var path = LeagueLogoMapper.GetLogoForLeague(game);

            // Assert
            Assert.Equal("/images/leagues/supercoppa-italiana.svg", path);
        }

        [Theory]
        [InlineData("Super Cup", "")]
        [InlineData("Supercup", "")]
        [InlineData("UEFA Super Cup", "")]
        [InlineData("Serie A", "/images/leagues/serie-a-logo-brandlogos.net_hklrxdbdu.svg")]
        [InlineData("Coppa Italia", "/images/leagues/Coppa_Italia-OFndl6WG7_brandlogos.net.svg")]
        [InlineData("Spanish Supercopa", "/images/leagues/Supercopa_de_Espa~na-logo_brandlogos.net_8b74ed.svg")]
        public void GetLogoForLeague_OtherCompetitions_NeverGetTheItalianSuperCupLogo(string league, string expected)
        {
            // Arrange
            var game = _fixture.Build<Game>()
                .With(g => g.League, league)
                .With(g => g.BBCLeague, string.Empty)
                .Create();

            // Act
            var path = LeagueLogoMapper.GetLogoForLeague(game);

            // Assert
            Assert.Equal(expected, path);
        }
    }
}
