using Xunit;

namespace Prediction.Tests;

public sealed class FeedincoHtmlFallbackTests
{
    private static readonly DateOnly Date = new(2026, 12, 2);

    private static string Row(string date, string tip, string marketMarkup = "") => $"""
        <div itemprop="broadcastOfEvent">
          <meta itemprop="url" content="https://www.feedinco.com/predictions/{date}/Home-vs-Away-prediction">
          <div itemprop="homeTeam">Home &amp; United</div>
          <div itemprop="awayTeam">Away</div>
          <div class="col tips_odds"><div>{tip}</div><div>1.75</div></div>
          <div class="tips_odds">68%</div>
          <div id="fixture_livescore">4 : 2</div>
          {marketMarkup}
        </div>
        """;

    [Fact]
    public void DatedPredictionHtmlRecoversTipAndProbabilityWithoutUsingLiveScore()
    {
        string html = Row("2026-12-01", "2") + Row("2026-12-02", "1") +
            Row("2026-12-03", "X") + Row("", "2");

        var match = Assert.Single(ProductionConsensusAggregator.ParseFeedincoHtml(html, Date, "predictions"));

        Assert.Equal("Home & United", match.HomeTeam);
        Assert.Equal("1", match.Tip);
        Assert.Equal(68, match.Prob);
        Assert.Equal("-", match.Score);
        Assert.Equal("-", match.BttsMarket);
        Assert.Equal("-", match.GoalsMarket);
    }

    [Theory]
    [InlineData("fulltime", "ft", "Away WIN", "2", "-", "-")]
    [InlineData("btts", "btts", "GG - Both to Score", "-", "YES", "-")]
    [InlineData("btts", "btts", "NG - No Goal", "-", "NO", "-")]
    [InlineData("overunder", "ou", "Under 3.5 Goals", "-", "-", "U3.5")]
    [InlineData("overunder", "ou", "Over 2.5 Goals", "-", "-", "O2.5")]
    public void MarketPagesRecoverOnlyTheirExplicitPrediction(
        string market, string suffix, string tip, string result, string btts, string goals)
    {
        string html = Row("2026-12-02", "1",
            $"<div id='fixture_{suffix}_tip'>{tip}</div><div class='greensm'>72%</div>");

        var match = Assert.Single(ProductionConsensusAggregator.ParseFeedincoHtml(html, Date, market));

        Assert.Equal(result, match.Tip);
        Assert.Equal(btts, match.BttsMarket);
        Assert.Equal(goals, match.GoalsMarket);
        Assert.Equal(72, match.Prob);
        Assert.Equal("-", match.Score);
    }

    [Theory]
    [InlineData("predictions", "unknown", "")]
    [InlineData("btts", "1", "<div id='fixture_btts_tip'>unknown</div>")]
    [InlineData("overunder", "1", "<div id='fixture_ou_tip'>Over 4.5 Goals</div>")]
    public void UnknownMarketsAreNotTurnedIntoPredictions(string market, string tip, string markup) =>
        Assert.Empty(ProductionConsensusAggregator.ParseFeedincoHtml(
            Row("2026-12-02", tip, markup), Date, market));

    [Fact]
    public void ChallengePageIsNotAcceptedAsAnEmptySuccessfulResponse() =>
        Assert.Throws<InvalidDataException>(() => ProductionConsensusAggregator.ParseFeedincoHtml(
            "<html><title>Just a moment...</title></html>", Date, "predictions"));
}
