using System.Text.Json;
using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class FlashscoreResultProviderTests
{
    private static readonly DateOnly Date = new(2026, 11, 8);

    [Fact]
    public void ParsesVerifiedFtAndFirstHalfScore()
    {
        var result = FlashscoreResultProvider.ParseVerifiedMatch(Date, "M109CYgU",
            "Crystal Palace", "Liverpool", "08.11.2026 15:00", "Finished", "1\n-\n3",
            ["1ST HALF", "0 - 1", "2ND HALF", "1 - 2"]);

        Assert.Equal("flashscore:M109CYgU", result.ExternalId);
        Assert.Equal("Flashscore", result.Source);
        Assert.Equal(1, result.HomeGoals);
        Assert.Equal(3, result.AwayGoals);
        Assert.Equal(0, result.HalfTimeHomeGoals);
        Assert.Equal(1, result.HalfTimeAwayGoals);
        Assert.True(result.IsRegulationTimeVerified);
    }

    [Fact]
    public void MissingFirstHalfScoreRemainsUnknown()
    {
        var result = FlashscoreResultProvider.ParseVerifiedMatch(Date, "match-id",
            "Home", "Away", "08.11.2026 15:00", "Finished", "2 - 1", ["2ND HALF", "1 - 1"]);

        Assert.Null(result.HalfTimeHomeGoals);
        Assert.Null(result.HalfTimeAwayGoals);
    }

    [Theory]
    [InlineData("After Extra Time", "")]
    [InlineData("Finished", "EXTRA TIME")]
    [InlineData("Finished", "PENALTIES")]
    public void ExtraTimeAndPenaltyResultsAreRejected(string status, string period)
    {
        Assert.Throws<JsonException>(() => FlashscoreResultProvider.ParseVerifiedMatch(Date,
            "match-id", "Home", "Away", "08.11.2026 15:00", status, "2 - 1",
            period.Length == 0 ? [] : [period]));
    }

    [Theory]
    [InlineData("07.11.2026 15:00", "08.11.2026")]
    [InlineData("08.11.2026 15:00", "2 - 1 aet")]
    [InlineData("08.11.2026 15:00", "0 - 1")]
    public void WrongDateOrInvalidAndImpossibleScoreAreRejected(string kickoff, string score)
    {
        Assert.Throws<JsonException>(() => FlashscoreResultProvider.ParseVerifiedMatch(Date,
            "match-id", "Home", "Away", kickoff, "Finished", score, ["1ST HALF", "1 - 0"]));
    }

    [Fact]
    public void AmbiguousFixtureRowsRemainUnresolved()
    {
        var target = new Prediction.Entities.Match
        {
            HomeTeam = "Sporting CP B",
            AwayTeam = "Amarante"
        };
        string[][] rows =
        [
            ["first", "Sporting CP B", "Amarante", "Finished", "2", "1", "https://first"],
            ["second", "Sporting CP B", "Amarante", "Finished", "0", "0", "https://second"]
        ];

        string[]? selected = FlashscoreResultProvider.SelectUniqueFixtureRow(
            target, rows, out string? ambiguity, out var error);

        Assert.Null(selected);
        Assert.Equal("Sporting CP B vs Amarante: multiple Flashscore fixtures matched.", ambiguity);
        Assert.Null(error);
    }

    [Fact]
    public void UniqueFixtureRowIsSelected()
    {
        var target = new Prediction.Entities.Match { HomeTeam = "Crystal Palace", AwayTeam = "Liverpool" };
        string[] row =
            ["match-id", "Crystal Palace", "Liverpool", "Finished", "1", "3", "https://www.flashscore.info/match/match-id/"];

        string[]? selected = FlashscoreResultProvider.SelectUniqueFixtureRow(
            target, [row], out string? ambiguity, out var error);

        Assert.Same(row, selected);
        Assert.Null(ambiguity);
        Assert.Null(error);
    }

    [Fact]
    public void InvalidUnrelatedRowsDoNotCauseTargetedCollectionErrors()
    {
        var target = new Prediction.Entities.Match { HomeTeam = "Crystal Palace", AwayTeam = "Liverpool" };
        string[] valid =
            ["match-id", "Crystal Palace", "Liverpool", "Finished", "1", "3", "https://www.flashscore.info/match/match-id/"];
        string[][] rows =
        [
            [],
            ["bad", "", "Away", "", "", "", ""],
            ["other", "Chelsea", "Everton", "Finished", "1", "0", ""],
            valid
        ];

        Assert.Same(valid, FlashscoreResultProvider.SelectUniqueFixtureRow(
            target, rows, out var ambiguity, out var error));
        Assert.Null(ambiguity);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("", "https://www.flashscore.info/match/id/")]
    [InlineData("id", "")]
    public void InvalidTargetedFixtureIsReportedAndNotSelected(string id, string url)
    {
        var target = new Prediction.Entities.Match { HomeTeam = "Home", AwayTeam = "Away" };
        string[][] rows = [[id, "Home", "Away", "Finished", "1", "0", url]];

        Assert.Null(FlashscoreResultProvider.SelectUniqueFixtureRow(
            target, rows, out var ambiguity, out var error));
        Assert.Null(ambiguity);
        Assert.Equal("Home vs Away: invalid result-list fixture identity or detail URL.", error);
    }

    [Fact]
    public void MalformedDuplicateDoesNotMakeAnotherFixtureLookUnique()
    {
        var target = new Prediction.Entities.Match { HomeTeam = "Home", AwayTeam = "Away" };
        string[][] rows =
        [
            ["missing-url", "Home", "Away"],
            ["valid", "Home", "Away", "Finished", "1", "0", "https://www.flashscore.info/match/valid/"]
        ];

        Assert.Null(FlashscoreResultProvider.SelectUniqueFixtureRow(
            target, rows, out var ambiguity, out var error));
        Assert.NotNull(ambiguity);
        Assert.NotNull(error);
    }
}
