using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class CaptureMatchAiSuggesterTests
{
    [Fact]
    public void FindsNameVariantCandidatesButDoesNotMergeThem()
    {
        var first = Fixture("Fenerbahçe", "Erzurum BB", "TURKEY SUPER LIG", "Forebet", "forebet:1");
        var second = Fixture("Fenerbahce", "Erzurumspor", "TURKEY SUPER LIG", "SoccerVista", "soccervista:1");

        var candidate = Assert.Single(CaptureMatchAiSuggester.FindPotentialPairs([first, second]));

        Assert.Equal("Fenerbahçe", candidate.First.HomeTeam);
        Assert.Equal("Fenerbahce", candidate.Second.HomeTeam);
        Assert.InRange(candidate.NameMatches, 1, 2);
    }

    [Fact]
    public void ComparesCurrentCaptureAgainstPersistedAliases()
    {
        var captured = Fixture("Fenerbahce", "Erzurum BB", "TURKEY SUPER LIG",
            "Forebet", "forebet:1");
        var stored = Fixture("Fenerbahçe", "Erzurumspor", "TURKEY SUPER LIG",
            "SoccerVista", "soccervista:1") with { Origin = "stored" };

        var candidate = Assert.Single(CaptureMatchAiSuggester.FindPotentialPairs([captured], [stored]));

        Assert.Equal("capture", candidate.First.Origin);
        Assert.Equal("stored", candidate.Second.Origin);
    }

    [Fact]
    public void SkipsDifferentCompetitionsAndAlreadyLinkedProviderIds()
    {
        var first = Fixture("Blackburn Rovers", "Charlton Athletic",
            "ENGLAND CHAMPIONSHIP", "Forebet", "forebet:1");
        var differentLeague = Fixture("Blackburn", "Charlton",
            "ENGLAND LEAGUE ONE", "SoccerVista", "soccervista:1");
        var conflictingId = Fixture("Blackburn", "Charlton",
            "ENGLAND CHAMPIONSHIP", "Forebet", "forebet:2");
        var sameProviderId = Fixture("Blackburn", "Charlton",
            "ENGLAND CHAMPIONSHIP", "Forebet", "forebet:1");

        Assert.Empty(CaptureMatchAiSuggester.FindPotentialPairs([first, differentLeague]));
        Assert.Single(CaptureMatchAiSuggester.FindPotentialPairs([first, conflictingId]));
        Assert.Empty(CaptureMatchAiSuggester.FindPotentialPairs([first, sameProviderId]));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", null)]
    public void ParsesSuggestionVerdict(string value, bool? expected)
    {
        var suggestion = CaptureMatchAiSuggester.ParseResponse(
            $"{{\"same_fixture\":{value},\"reason\":\"Names align.\"}}");

        Assert.Equal(expected, suggestion.SameFixture);
        Assert.Equal("Names align.", suggestion.Reason);
    }

    [Fact]
    public void RejectsMalformedVerdictsAndMissingReasons()
    {
        Assert.Throws<InvalidDataException>(() => CaptureMatchAiSuggester.ParseResponse(
            """{"same_fixture":"yes","reason":"Names align."}"""));
        Assert.Throws<InvalidDataException>(() => CaptureMatchAiSuggester.ParseResponse(
            """{"same_fixture":true,"reason":" "}"""));
    }

    private static CaptureMatchFixture Fixture(string home, string away, string league,
        string source, string sourceId) =>
        new(home, away, league, [$"{source}:{sourceId}"], "capture");
}
