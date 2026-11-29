using Newtonsoft.Json.Linq;
using Prediction.Entities;
using Prediction.ML;
using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class SoccerPlatformTests
{
    private static JObject Row(string home, string date, string pick = "1") => new()
    {
        ["date_time"] = date, ["home_team"] = home, ["away_team"] = "Away",
        ["country"] = "Turkey", ["league"] = "Süper Lig", ["pick"] = pick,
        ["prob_home"] = 60, ["prob_draw"] = 28, ["prob_away"] = 12, ["ft_score"] = "3-0"
    };

    [Fact]
    public void ParsesOnlyUpcomingLocalDateAndPreservesDoubleChanceWithoutScore()
    {
        var json = new JObject { ["matches"] = new JArray(
            Row("First", "2030-01-01T23:30:00Z", "1X"),
            Row("Second", "2030-01-02T12:00:00Z"),
            Row("Wrong date", "2030-01-02T23:30:00Z"),
            Row("Started", "2030-01-01T23:00:00Z"),
            Row("Missing timezone", "2030-01-02T12:00:00"),
            Row("Invalid", "2030-01-02T12:00:00Z", "GG")) };
        var matches = ProductionConsensusAggregator.ParseSoccerPlatformResponse(
            json.ToString(), new DateOnly(2030, 1, 2), DateTimeOffset.Parse("2030-01-01T23:00:00Z"));
        Assert.Equal(2, matches.Count);
        Assert.Equal("1X", matches[0].Tip);
        Assert.Null(matches[0].Prob);
        Assert.Equal("-", matches[0].Score);
        Assert.Equal("TURKEY SUPER LIG", LeagueTicketSelector.GetAllowedLeagueIdentity(matches[0].League));
        Assert.Equal(60, matches[1].Prob);
        Assert.Equal(DateTime.Parse("2030-01-02T12:00:00Z").ToUniversalTime(), matches[1].PredictionValidUntilUtc);
    }

    [Fact]
    public void InvalidResponseIsNotSilentlyAccepted() =>
        Assert.Throws<InvalidDataException>(() => ProductionConsensusAggregator.ParseSoccerPlatformResponse(
            "{}", new DateOnly(2030, 1, 2), DateTimeOffset.UtcNow));

    [Fact]
    public void AttachesOnlyUniqueAllowedFixtureAndRejectsDuplicateSourceRows()
    {
        var aggregator = new ProductionConsensusAggregator("2030-01-02");
        var fixtures = new List<SiteMatch>
        {
            Fixture("Alpha United", "England Premier League"),
            Fixture("Alpha City", "England Premier League"),
            Fixture("Other", "England Premier League"),
            Fixture("Valid", "England Premier League")
        };
        aggregator.ExecutePipeline([], [], [], [], [], [], fixtures, [], [], [], []);
        var predictions = new List<SiteMatch>
        {
            Fixture("Alpha", "England Premier League"),
            Fixture("Other", "France Ligue 1"),
            Fixture("Valid", "England Premier League"),
            Fixture("Valid", "England Premier League")
        };
        Assert.Equal(0, aggregator.AttachSoccerPlatformExperiment(predictions));
        Assert.All(aggregator.UnifiedMatches, match => Assert.False(match.Sources.ContainsKey("SoccerPlatform")));
        Assert.Equal(1, aggregator.AttachSoccerPlatformExperiment([Fixture("Valid", "England Premier League")]));
        Assert.Equal("1", aggregator.UnifiedMatches.Single(m => m.HomeOrig == "Valid").Sources["SoccerPlatform"]!.Tip);
    }

    [Fact]
    public void ExperimentRemainsVisibleButCannotAffectConsensusOrTraining()
    {
        var match = new Match
        {
            HomeTeam = "Home", AwayTeam = "Away", MatchDate = new DateOnly(2030, 1, 2),
            PredictionSnapshots =
            [
                new PredictionSnapshot { Source = "Forebet", PredictedResult = "1", CapturedAtUtc = DateTime.Parse("2030-01-01T10:00:00Z").ToUniversalTime() },
                new PredictionSnapshot { Source = " SoccerPlatform ", PredictedResult = "2", Confidence = .99, CapturedAtUtc = DateTime.Parse("2030-01-01T10:00:00Z").ToUniversalTime() }
            ]
        };
        var display = Assert.Single(PredictionReportFixtures.Consolidate([match]));
        Assert.Equal(2, CalibrationAnalyzer.AllLatestPerSource(display).Count);
        Assert.Single(CalibrationAnalyzer.LatestPerSource(display));
        Assert.Single(WeightedConsensusCalculator.GetEligiblePredictions(display));
        Assert.Equal("1", PredictionConsensus.Build(display).Result.Pick);
        var before = FootballModelTrainer.BuildMatchFeatureRow(display);
        display.PredictionSnapshots = display.PredictionSnapshots.Where(s => !CalibrationAnalyzer.IsExperimentalSource(s.Source)).ToList();
        var after = FootballModelTrainer.BuildMatchFeatureRow(display);
        Assert.NotNull(before);
        Assert.Equal(after!.SourceCount, before.SourceCount);
        Assert.Equal(after.HomeVoteShare, before.HomeVoteShare);
        Assert.Equal(after.AwayVoteShare, before.AwayVoteShare);
    }

    [Theory]
    [InlineData("1X", "1", true)]
    [InlineData("1X", "2", false)]
    [InlineData("X2", "X", true)]
    [InlineData("12", "X", false)]
    [InlineData("2", "2", true)]
    [InlineData("unknown", "1", null)]
    public void GradesExperimentMarketsSeparately(string pick, string result, bool? expected) =>
        Assert.Equal(expected, CalibrationAnalyzer.SoccerPlatformPickCorrect(pick, result));

    private static SiteMatch Fixture(string home, string league) => new()
    {
        SiteName = "Feedinco", HomeTeam = home, AwayTeam = "Away", League = league, Tip = "1"
    };
}
