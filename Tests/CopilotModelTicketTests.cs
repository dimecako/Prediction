using Prediction.Entities;
using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class CopilotModelTicketTests
{
    [Fact]
    public void ResearchRequiresSourcesReturnedBySuccessfulWebSearch()
    {
        const string url = "https://club.example/preview";
        const string response = """
            {"fixtures":[{"matchId":17,"summary":"Team update","sources":[{"title":"Club preview","url":"https://club.example/preview"}]}]}
            """;

        var research = CopilotModelTicketParser.ParseResearch(response, [17],
            [$"{{\"url\":\"{url}\"}}"]);

        Assert.Equal(url, Assert.Single(Assert.Single(research.Fixtures).Sources).Url);
    }

    [Fact]
    public void ResearchRejectsFabricatedOrUnsearchedSourceUrls()
    {
        const string response = """
            {"fixtures":[{"matchId":17,"summary":"Team update","sources":[{"title":"Club preview","url":"https://club.example/preview"}]}]}
            """;

        Assert.Throws<InvalidDataException>(() =>
            CopilotModelTicketParser.ParseResearch(response, [17], ["successful search with unrelated results"]));
    }

    [Fact]
    public void PredictionsMustMatchFixtureAndMarketCandidateList()
    {
        const string response = """
            {"predictions":[{"matchId":17,"market":"BTTS","pick":"YES","confidence":0.67,"reason":"Recent team form"}]}
            """;
        IReadOnlyDictionary<long, IReadOnlySet<string>> candidates =
            new Dictionary<long, IReadOnlySet<string>>
            {
                [17] = new HashSet<string>(["BTTS|YES"], StringComparer.Ordinal)
            };

        var prediction = Assert.Single(CopilotModelTicketParser.ParsePredictions(response, [17], candidates));

        Assert.Equal(0.67, prediction.Confidence);
    }

    [Fact]
    public void PredictionsRejectUnsupportedMarketsAndInvalidConfidence()
    {
        IReadOnlyDictionary<long, IReadOnlySet<string>> candidates =
            new Dictionary<long, IReadOnlySet<string>>
            {
                [17] = new HashSet<string>(["BTTS|YES"], StringComparer.Ordinal)
            };
        const string unsupported = """
            {"predictions":[{"matchId":17,"market":"1X2","pick":"X","confidence":0.67,"reason":"Draw"}]}
            """;
        const string invalidConfidence = """
            {"predictions":[{"matchId":17,"market":"BTTS","pick":"YES","confidence":1.1,"reason":"Overconfident"}]}
            """;

        Assert.Throws<InvalidDataException>(() =>
            CopilotModelTicketParser.ParsePredictions(unsupported, [17], candidates));
        Assert.Throws<InvalidDataException>(() =>
            CopilotModelTicketParser.ParsePredictions(invalidConfidence, [17], candidates));
    }

    [Fact]
    public void ModelTicketModesPassLedgerValidationAsExperimentalDailyTickets()
    {
        var ticket = TicketLedger.Create(new(2030, 1, 10), safe: false,
        [
            new SimulatedTicketSelection
            {
                Position = 1,
                MatchId = 1,
                Fixture = "Home vs Away",
                League = "England Premier League",
                KickoffUtc = new(2030, 1, 10, 15, 0, 0, DateTimeKind.Utc),
                Market = "BTTS",
                Pick = "YES",
                CalibrationKey = "COPILOT|model|BTTS|YES",
                Odds = 1.8m,
                BaseOdds = 1.8m
            }
        ], new(2030, 1, 10, 12, 0, 0, DateTimeKind.Utc), CopilotModelTicketModes.Gpt6Astra);

        TicketLedger.Validate(ticket);
        Assert.True(TicketLedger.IsDailyMode(ticket.Mode));
    }
}
