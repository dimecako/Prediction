using Prediction.Entities;
using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class DailyTicketSelectorTests
{
    private static readonly DateOnly Date = new(2030, 1, 1);
    private static readonly DateTime Now = new(2030, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AiShadowReordersSupportedMarketsWithoutMovingComboSlotsOrChangingPrices()
    {
        DailyTicketPick Pick(long id, string market, string pick, double? score) =>
            new(id, $"Fixture {id}", "England Premier League", Now.AddHours(1),
                new(market, pick, "", ""), 1.8 + id / 10.0, 1.8, null, 3, 4, "", score);
        var first = Pick(1, "1X2", "1", .4);
        var combo = Pick(2, "Combo", "BTTS & 3+", null);
        var last = Pick(3, "Goals", "O2.5", .8);
        var ranked = DailyAiShadow.RankCandidates([first, combo, last]);
        Assert.Equal([last, combo, first], ranked);
        Assert.Equal(2.1, ranked[0].Odds, 5);
        Assert.Equal(1.9, ranked[2].Odds, 5);
    }

    [Fact]
    public void AiShadowRejectsMissingScoresRatherThanCreatingFakeComparison()
    {
        var pick = new DailyTicketPick(1, "Fixture", "England Premier League", Now.AddHours(1),
            new("BTTS", "YES", "", ""), 2, 2, null, 3, 4, "", null);
        Assert.Throws<InvalidOperationException>(() => DailyAiShadow.RankCandidates([pick]));
    }

    [Fact]
    public void AiShadowReportUsesBothArmsAndRechecksPendingRecentDates()
    {
        var first = new DailyAiPick(1, "First", Now.AddHours(1), "1X2", "1", "", 2m, .6);
        var second = first with { MatchId = 2, Fixture = "Second", AiScore = .8 };
        var capture = new DailyAiCapture(Date, Now, 1, 2, [first], [second]);
        var results = new Dictionary<long, MatchResult> { [2] = new() { HomeGoals = 1, Result = "1" } };
        var day = Assert.Single(DailyAiShadow.Analyze([capture], results).Days);
        Assert.Equal(SimulatedTicketStatus.Pending, day.Baseline!.Status);
        Assert.Equal(SimulatedTicketStatus.Won, day.Challenger!.Status);
        Assert.Equal(first.MatchId, Assert.Single(day.Removed).Selection.MatchId);
        Assert.Equal(second.MatchId, Assert.Single(day.Added).Selection.MatchId);
        Assert.Equal([Date], DailyRunPlan.PendingAiDates([capture], results, Date.AddDays(2)));
        Assert.Empty(DailyRunPlan.PendingAiDates([capture], results, Date.AddDays(3)));
    }

    [Fact]
    public void AiShadowCapturesProspectivePairedSelectionsAndReadsFrozenData()
    {
        var training = Enumerable.Range(10, 30).Select(i =>
        {
            var match = Fixture(i);
            match.MatchDate = Date.AddDays(-2);
            match.KickoffUtc = Now.AddDays(-2).AddHours(2);
            foreach (var snapshot in match.PredictionSnapshots)
                snapshot.CapturedAtUtc = Now.AddDays(-2);
            match.Result = new MatchResult
            {
                Result = i % 2 == 0 ? "1" : "2", HomeGoals = i % 2 == 0 ? 2 : 0,
                AwayGoals = i % 2 == 0 ? 1 : 2, Btts = i % 2 == 0,
                TotalGoals = i % 2 == 0 ? 3 : 2, CollectedAtUtc = Now.AddDays(-1)
            };
            return match;
        }).ToList();
        var first = Fixture(1);
        var second = Fixture(2);
        var capture = DailyAiShadow.Capture([first, second], [Offer(first), Offer(second)],
            Date, Now, 1, training, _ => { });
        Assert.Equal(2, capture.EligibleCount);
        Assert.Single(capture.Baseline);
        Assert.Single(capture.Challenger);
        Assert.All(capture.Baseline.Concat(capture.Challenger), pick => Assert.NotNull(pick.AiScore));

        var run = new FtShadowRun
        {
            Experiment = DailyAiShadow.Experiment, MatchDate = Date, CapturedAtUtc = Now,
            RequestedCount = 1, FrozenJson = System.Text.Json.JsonSerializer.Serialize(capture)
        };
        var restored = DailyAiShadow.Read(run);
        Assert.Equal(capture.Baseline, restored.Baseline);
        Assert.Equal(capture.Challenger, restored.Challenger);
        run.Experiment = "different";
        Assert.Throws<InvalidDataException>(() => DailyAiShadow.Read(run));
    }

    [Fact]
    public void AiShadowDoesNotTrainOnResultsCollectedAfterCaptureForFutureTarget()
    {
        var training = Enumerable.Range(10, 12).Select(i =>
        {
            var match = Fixture(i);
            match.MatchDate = Date.AddDays(1);
            match.KickoffUtc = Now.AddDays(1).AddHours(2);
            foreach (var snapshot in match.PredictionSnapshots)
                snapshot.CapturedAtUtc = Now.AddDays(1);
            match.Result = new MatchResult
            {
                Result = i % 2 == 0 ? "1" : "2", HomeGoals = i % 2 == 0 ? 2 : 0,
                AwayGoals = i % 2 == 0 ? 1 : 2, Btts = i % 2 == 0,
                TotalGoals = i % 2 == 0 ? 3 : 2, CollectedAtUtc = Now.AddDays(1).AddHours(4)
            };
            return match;
        }).ToList();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DailyAiShadow.Capture([], [], Date.AddDays(2), Now, 1, training, _ => { }));
        Assert.Contains("Insufficient historical data", ex.Message);
    }

    [Fact]
    public void WeightedShadowSwapsEquallyQualifiedPicksWithoutChangingCountOrPrice()
    {
        var first = WithVotes(Fixture(1), ("A", "X"), ("B", "1"), ("C", "1"), ("D", "1"));
        var second = WithVotes(Fixture(2), ("A", "1"), ("B", "1"), ("C", "1"), ("D", "X"));
        var historical = WithVotes(Fixture(3), ("a", "1"), ("d", "X"));
        historical.MatchDate = Date.AddDays(-2);
        historical.KickoffUtc = Now.AddDays(-2).AddHours(2);
        historical.Result = new() { HomeGoals = 1, AwayGoals = 0, Result = "1", CollectedAtUtc = Now.AddDays(-1) };
        foreach (var snapshot in historical.PredictionSnapshots)
        {
            snapshot.CapturedAtUtc = Now.AddDays(-2);
            snapshot.Btts = snapshot.Source == "a" ? "YES" : "NO";
        }
        var late = WithVotes(Fixture(4), ("A", "X"), ("D", "1"));
        late.MatchDate = historical.MatchDate;
        late.KickoffUtc = historical.KickoffUtc;
        late.Result = new() { HomeGoals = 1, AwayGoals = 0, Result = "1", CollectedAtUtc = Now };
        foreach (var snapshot in late.PredictionSnapshots)
            snapshot.CapturedAtUtc = Now.AddDays(-2);
        var started = WithVotes(Fixture(5), ("A", "1"), ("B", "1"), ("C", "1"), ("D", "1"));

        var capture = DailyWeightedShadow.Capture([first, second, started],
            [Offer(first), Offer(second), Offer(started) with { KickoffUtc = Now }],
            Date, Now, 1, [historical, late], _ => { });

        Assert.Equal(2, capture.EligibleCount);
        var before = Assert.Single(capture.Baseline);
        var after = Assert.Single(capture.Challenger);
        Assert.Equal(first.Id, before.MatchId);
        Assert.Equal(second.Id, after.MatchId);
        Assert.Equal(before.Agreement, after.Agreement);
        Assert.Equal(1.8m, after.Odds);
        Assert.Equal(before.Odds, after.Odds);
        Assert.True(after.WeightedSupport > before.WeightedSupport);
        Assert.Equal(4, capture.Weights.Count);
        Assert.Contains(new SourceMarketWeight("a", ConsensusMarket.Result, 1, 1), capture.Weights);
        Assert.Contains(new SourceMarketWeight("a", ConsensusMarket.Btts, 0, 1), capture.Weights);
        Assert.Contains(new SourceMarketWeight("d", ConsensusMarket.Result, 0, 1), capture.Weights);
        Assert.Contains(new SourceMarketWeight("d", ConsensusMarket.Btts, 1, 1), capture.Weights);

        var lines = new List<string>();
        DailyWeightedShadow.WriteReport([capture], new Dictionary<long, MatchResult>
        {
            [second.Id] = new() { HomeGoals = 1, AwayGoals = 0, Result = "1" }
        }, lines.Add);
        Assert.Contains(lines, line => line.Contains("[DAILY-WEIGHTED baseline] Tickets=1 Won=0 Lost=0 Pending=1"));
        Assert.Contains(lines, line => line.Contains("[DAILY-WEIGHTED weighted] Tickets=1 Won=1 Lost=0 Pending=0"));
        Assert.Contains(lines, line => line.Contains("[DAILY-WEIGHTED added] Picks=1 Won=1 Lost=0 Pending=0"));
        Assert.Equal([Date], DailyRunPlan.PendingWeightedDates([capture], new Dictionary<long, MatchResult>
        {
            [first.Id] = new() { HomeGoals = 1, Result = "1" }
        }, Date.AddDays(2)));
        Assert.Empty(DailyRunPlan.PendingWeightedDates([capture], new Dictionary<long, MatchResult>(), Date.AddDays(3)));
    }

    [Fact]
    public void WeightedShadowWithoutTrainedSourcesPreservesBaselineAndDoesNotFillShortTickets()
    {
        var match = Fixture(1);
        var capture = DailyWeightedShadow.Capture([match], [Offer(match)], Date, Now, 15, [], _ => { });

        Assert.Empty(capture.Weights);
        var pick = Assert.Single(capture.Baseline);
        Assert.Equal(pick, Assert.Single(capture.Challenger));
        Assert.Equal(pick.Agreement, pick.WeightedSupport);
    }

    private static Match WithVotes(Match match, params (string Source, string Pick)[] votes)
    {
        match.PredictionSnapshots = votes.Select(v => new PredictionSnapshot
        {
            Source = v.Source, PredictedResult = v.Pick, Confidence = .75, CapturedAtUtc = Now
        }).ToList();
        return match;
    }

    [Fact]
    public void DailyAndFixedDoNotSelectWithoutExactHistory()
    {
        var match = Fixture(1);
        Assert.Null(DailyTicketSelector.Select(match, Offer(match)).Pick);
        Assert.Empty(DailyTicketSelector.BuildFixed([match], [Offer(match)], Date, Now, 15).Picks);
    }

    [Fact]
    public void SuccessfullyLoadedButEmptyHistoryIsQualityRejectionNotTechnicalFailure()
    {
        var match = Fixture(1);
        var offer = Offer(match);
        var emptyHistory = new Tally();
        var daily = DailyTicketSelector.Build([match], [offer], Date, Now, 15, false,
            calibration: emptyHistory);
        var fixedTicket = DailyTicketSelector.BuildFixed([match], [offer], Date, Now, 15,
            calibration: emptyHistory);
        Assert.Empty(daily.Picks);
        Assert.True(daily.NoSelection);
        Assert.Empty(fixedTicket.Picks);
        Assert.True(fixedTicket.NoSelection);
    }

    [Theory]
    [InlineData(1.2)]
    [InlineData(-.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidSourceProbabilityCannotEnterDailyOrFixedTickets(double confidence)
    {
        var match = Fixture(1, confidence);
        var offer = Offer(match);
        Assert.Null(Select(match, offer).Pick);
        var daily = Build([match], [offer], 15, false);
        var fixedTicket = DailyTicketSelector.BuildFixed([match], [offer], Date, Now, 15,
            calibration: TicketSelectorTests.Calibrate(match));
        Assert.Empty(daily.Picks);
        Assert.False(daily.NoSelection);
        Assert.Empty(fixedTicket.Picks);
        Assert.False(fixedTicket.NoSelection);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ValidDrawOrTiedVotesAreAbstentionNotTechnicalFailure(bool draw)
    {
        var match = Fixture(1);
        int i = 0;
        foreach (var snapshot in match.PredictionSnapshots)
            snapshot.PredictedResult = draw ? "X" : new[] { "1", "X", "2" }[i++];
        var offer = Offer(match) with
        {
            Odds = new Dictionary<string, double> { ["1"] = 1.8, ["2"] = 3.2, ["3"] = 2.4 }
        };
        var daily = Build([match], [offer], 15, false);
        var fixedTicket = DailyTicketSelector.BuildFixed([match], [offer], Date, Now, 15,
            calibration: new Tally());
        Assert.Empty(daily.Picks);
        Assert.True(daily.NoSelection);
        Assert.Empty(fixedTicket.Picks);
        Assert.True(fixedTicket.NoSelection);
    }

    [Fact]
    public void QualifiedDailyFixIncludesVersionAndHistoryEvidence()
    {
        var match = Fixture(1);
        var decision = Select(match, Offer(match));
        Assert.Equal("1", decision.Pick!.Candidate.Pick);
        Assert.Equal(.8, decision.Pick.HistoricalAccuracy);
        Assert.Equal(100, decision.Pick.HistoricalSample);
        Assert.Contains("Policy=exact-market-v2", decision.Pick.Evidence);
        Assert.Null(match.Result);
    }

    [Fact]
    public void LowOddsDoNotAutomaticallyBecomeHalfTimeCombo()
    {
        var match = Fixture(1);
        var offer = Offer(match, baseOdds: 1.3, extraOdds: new Dictionary<string, double> { ["7"] = 1.9 });
        Assert.Null(Select(match, offer).Pick);
    }

    [Theory]
    [InlineData(1.59, false)]
    [InlineData(1.6, true)]
    public void ExactQualifiedAlternativesRequireValidMinimumOdds(double odds, bool expected)
    {
        var match = Fixture(1);
        var decision = Select(match, Offer(match, baseOdds: 1.4,
            extraOdds: new Dictionary<string, double> { ["50723"] = odds }));
        Assert.Equal(expected, decision.Pick != null);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidAlternativePriceIsSurfacedAsDataError(double odds)
    {
        var match = Fixture(1);
        Assert.Throws<InvalidOperationException>(() => Select(match, Offer(match, baseOdds: 1.4,
            extraOdds: new Dictionary<string, double> { ["50723"] = odds })));
    }

    [Fact]
    public void HighOddsCanUseOverWithExactHistory()
    {
        var match = Fixture(1);
        var decision = Select(match, Offer(match, baseOdds: 2.2,
            extraOdds: new Dictionary<string, double> { ["24"] = 1.8 }));
        Assert.Equal("O2.5", decision.Pick!.Candidate.Pick);
    }

    [Theory]
    [InlineData(1.3)]
    [InlineData(1.8)]
    [InlineData(2.4)]
    public void MixedDailyEvaluatesGoalsRegardlessOfWinnerOdds(double winnerOdds)
    {
        var match = Fixture(1);
        var goals = TicketMarkets.BuildDailyCandidates(match).Single(c => c.Pick == "O2.5");
        var history = new Tally();
        for (int i = 0; i < 100; i++)
            history.Add(goals.Key, i < 90);

        var pick = DailyTicketSelector.Select(match,
            Offer(match, winnerOdds, new Dictionary<string, double> { ["24"] = 1.9 }),
            calibration: history, requireHistoricalQualification: false).Pick;

        Assert.NotNull(pick);
        Assert.Equal("O2.5", pick.Candidate.Pick);
        Assert.Equal(1.9, pick.BaseOdds);
        Assert.Equal(100, pick.HistoricalSample);
    }

    [Fact]
    public void MixedDailyCanKeepWinnerAbovePreviousTwoPointZeroLimit()
    {
        var match = Fixture(1);
        var pick = DailyTicketSelector.Select(match, Offer(match, 2.4),
            calibration: new Tally(), requireHistoricalQualification: false).Pick;

        Assert.Equal("1X2", pick!.Candidate.Market);
        Assert.Equal("1", pick.Candidate.Pick);
        Assert.Equal(2.4, pick.Odds);
    }

    [Theory]
    [InlineData("BTTS", "NO", "273")]
    [InlineData("Goals", "U2.5", "22")]
    public void MixedDailyAddsNegativeBttsAndUnderWithExactHistory(string market, string signal, string code)
    {
        var match = Fixture(1);
        foreach (var snapshot in match.PredictionSnapshots)
        {
            snapshot.Btts = "NO";
            snapshot.Goals = "U2.5";
        }
        var pick = Select(match, Offer(match, 1.3,
            new Dictionary<string, double> { [code] = 1.8 })).Pick;

        Assert.NotNull(pick);
        Assert.Equal(market, pick.Candidate.Market);
        Assert.Equal(signal, pick.Candidate.Pick);
        Assert.Equal(100, pick.HistoricalSample);
        Assert.True(TicketMarkets.IsCorrect(pick.Candidate, new MatchResult
        {
            HomeGoals = 1, AwayGoals = 0
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DrawOrTiedWinnerVotesDoNotBlockIndependentGoals(bool draw)
    {
        var match = Fixture(1);
        int i = 0;
        foreach (var snapshot in match.PredictionSnapshots)
            snapshot.PredictedResult = draw ? "X" : new[] { "1", "X", "2" }[i++];
        var offer = Offer(match, extraOdds: new Dictionary<string, double>
        {
            ["2"] = 3.2, ["24"] = 1.8
        });

        var result = DailyTicketSelector.Build([match], [offer], Date, Now, 15, false,
            calibration: new Tally(), requireHistoricalQualification: false);

        var pick = Assert.Single(result.Picks);
        Assert.Equal("O2.5", pick.Candidate.Pick);
        Assert.Equal(3, pick.TotalVotes);
        Assert.Equal(3, pick.MatchingVotes);
        Assert.DoesNotContain(result.Picks, p => p.Candidate.Pick == "X");
        Assert.Single(TicketLedger.CreateDaily(Date, result.Picks, Now, false).Selections);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AdditionalDailyMarketsCannotBypassSourceCoverage(int sources)
    {
        var match = Fixture(1);
        match.PredictionSnapshots = match.PredictionSnapshots.Take(sources).ToList();
        foreach (var snapshot in match.PredictionSnapshots)
        {
            snapshot.Btts = "NO";
            snapshot.Goals = "U2.5";
        }
        var decision = DailyTicketSelector.Select(match, Offer(match, 1.3,
            new Dictionary<string, double> { ["273"] = 1.8, ["22"] = 1.8 }),
            calibration: new Tally(), requireHistoricalQualification: false);

        Assert.Null(decision.Pick);
    }

    [Fact]
    public void MixedDailyKeepsOnlyBestMarketPerFixture()
    {
        var match = Fixture(1);
        var history = TicketSelectorTests.Calibrate(match, correct: 70, comboCorrect: 60);
        var goals = TicketMarkets.BuildDailyCandidates(match).Single(c => c.Pick == "O2.5");
        for (int i = 0; i < 100; i++)
            history.Add(goals.Key, true);
        var offer = Offer(match, extraOdds: new Dictionary<string, double>
        {
            ["24"] = 1.8, ["272"] = 1.8, ["303"] = 1.8
        });

        var result = DailyTicketSelector.Build([match], [offer], Date, Now, 15, false,
            calibration: history, requireHistoricalQualification: false);

        Assert.Equal("O2.5", Assert.Single(result.Picks).Candidate.Pick);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothModesReturnFifteenOnlyWhenFifteenPass(bool leagueOnly)
    {
        var matches = Enumerable.Range(1, 20).Select(i => Fixture(i)).ToList();
        var result = Build(matches, matches.Select(m => Offer(m)).ToList(), 15, leagueOnly);
        Assert.Equal(15, result.Picks.Count);
        Assert.Equal(15, result.Picks.Select(p => p.MatchId).Distinct().Count());
    }

    [Fact]
    public void RankingUsesExactHistoryNotHigherSourceProbability()
    {
        var strongSource = Fixture(1, .9);
        var strongHistory = Fixture(2, .6);
        var tally = TicketSelectorTests.Calibrate(strongSource, correct: 70);
        foreach (var candidate in TicketMarkets.BuildCalibrationCandidates(strongHistory, true).DistinctBy(c => c.Key))
            for (int i = 0; i < 100; i++) tally.Add(candidate.Key, i < 90);
        var result = DailyTicketSelector.Build([strongSource, strongHistory],
            [Offer(strongSource), Offer(strongHistory)], Date, Now, 2, false, calibration: tally);
        Assert.Equal([2L, 1L], result.Picks.Select(p => p.MatchId));
    }

    [Fact]
    public void RankingUsesCombinedConfidenceWhenHistoricalEvidenceIsEqual()
    {
        var lowerConfidence = Fixture(1, .70);
        var higherConfidence = Fixture(2, .90);
        var result = DailyTicketSelector.Build([lowerConfidence, higherConfidence],
            [Offer(lowerConfidence), Offer(higherConfidence)], Date, Now, 2, false,
            calibration: new Tally(), requireHistoricalQualification: false);

        Assert.Equal([2L, 1L], result.Picks.Select(p => p.MatchId));
    }

    [Fact]
    public void DailyAndFixedTicketsUseOnlyConfiguredLeaguesWithoutPriority()
    {
        var matches = Enumerable.Range(1, 4).Select(i => Fixture(i)).ToList();
        string[] leagues = ["FRANCE 1", "ENGLAND 1", "SWEDEN 3", "UEFA Champions League"];
        for (int i = 0; i < matches.Count; i++)
            matches[i].League = leagues[i];
        var offers = matches.Select((match, index) => Offer(match) with { League = leagues[index] }).ToList();
        var calibration = TicketSelectorTests.Calibrate(matches[0]);

        var daily = DailyTicketSelector.Build(matches, offers, Date, Now, 4, false,
            calibration: calibration);
        var fixedTicket = DailyTicketSelector.BuildFixed(matches, offers, Date, Now, 4,
            calibration: calibration);

        Assert.Equal(new long[] { 1, 2, 4 }, daily.Picks.Select(p => p.MatchId));
        Assert.Equal(new long[] { 1, 2, 4 }, fixedTicket.Picks.Select(p => p.MatchId));
        Assert.Equal(1, daily.ExcludedLeagues);
    }

    [Fact]
    public void ExcludesWrongDatesStartedAndUnmatchedFixtures()
    {
        var matches = Enumerable.Range(1, 4).Select(i => Fixture(i)).ToList();
        matches[1].MatchDate = Date.AddDays(-1);
        var result = Build(matches, [Offer(matches[0]), Offer(matches[1]),
            Offer(matches[2]) with { KickoffUtc = Now }], 15, false);
        Assert.Equal(1, Assert.Single(result.Picks).MatchId);
        Assert.Contains(result.Rejections, r => r.Contains("zapocnal"));
        Assert.Contains(result.Rejections, r => r.Contains("Nema Maxbet"));
    }

    [Fact]
    public void DeduplicatesMatchingOffersAndKeepsBestCoveredRecord()
    {
        var first = Fixture(1);
        var duplicate = Fixture(2);
        duplicate.HomeTeam = first.HomeTeam;
        duplicate.AwayTeam = first.AwayTeam;
        duplicate.PredictionSnapshots.Add(new() { Source = "Fourth", PredictedResult = "1", Confidence = .75 });
        var result = Build([first, duplicate], [Offer(first)], 15, false);
        Assert.Equal(1, result.Duplicates);
        Assert.Equal(2, Assert.Single(result.Picks).MatchId);
    }

    [Fact]
    public void FixedAiChecksAllQualifiedCandidatesBeforeTakingFifteen()
    {
        var matches = Enumerable.Range(1, 20).Select(i => Fixture(i)).ToList();
        var evaluated = new List<long>();
        var result = DailyTicketSelector.BuildFixed(matches, matches.Select(m => Offer(m)).ToList(),
            Date, Now, 15, (match, _) =>
            {
                evaluated.Add(match.Id);
                return match.Id <= 3 ? .54 : .65;
            }, TicketSelectorTests.Calibrate(matches[0]));
        Assert.Equal(20, evaluated.Count);
        Assert.Equal(17, result.Eligible);
        Assert.Equal(15, result.Picks.Count);
        Assert.All(result.Picks, p => Assert.True(p.MatchId > 3));
        Assert.Equal(15, TicketLedger.CreateFixedAuto(Date, result.Picks, Now).Selections.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1.01)]
    public void FixedAiRejectsUnknownOrInvalidProbabilities(double? probability)
    {
        var match = Fixture(1);
        var result = DailyTicketSelector.BuildFixed([match], [Offer(match)], Date, Now, 15,
            (_, _) => probability, TicketSelectorTests.Calibrate(match));
        Assert.Empty(result.Picks);
        Assert.Contains("AI confidence", Assert.Single(result.Rejections));
    }

    [Fact]
    public void NoForcedFillingAndNoHistoryFallback()
    {
        var matches = new[] { Fixture(1), Fixture(2, .6) };
        var result = Build(matches, matches.Select(m => Offer(m)).ToList(), 15, false,
            TicketSelectorTests.Calibrate(matches[0]));
        Assert.Equal(1, Assert.Single(result.Picks).MatchId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public void MoreThanFifteenOrZeroIsRejected(int count)
    {
        Assert.Throws<ArgumentException>(() => Build([], [], count, false));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DailyTicketSelector.BuildFixed([], [], Date, Now, count));
    }

    private static DailyTicketDecision Select(Match match, BookmakerMatch offer) =>
        DailyTicketSelector.Select(match, offer, calibration: TicketSelectorTests.Calibrate(match));

    private static DailyTicketSelection Build(IReadOnlyList<Match> matches,
        IReadOnlyList<BookmakerMatch> offers, int count, bool leagueOnly, Tally? tally = null) =>
        DailyTicketSelector.Build(matches, offers, Date, Now, count, leagueOnly,
            calibration: tally ?? (matches.Count > 0 ? TicketSelectorTests.Calibrate(matches[0]) : new()));

    private static Match Fixture(int id, double confidence = .75)
    {
        var match = TicketSelectorTests.Fixture();
        match.Id = id;
        match.League = "ITALY 1";
        match.MatchDate = Date;
        match.HomeTeam = $"Home{id:D2}";
        match.AwayTeam = $"Away{id:D2}";
        foreach (var s in match.PredictionSnapshots) { s.Confidence = confidence; s.CapturedAtUtc = Now; }
        return match;
    }

    private static BookmakerMatch Offer(Match match, double baseOdds = 1.8,
        IReadOnlyDictionary<string, double>? extraOdds = null)
    {
        var odds = new Dictionary<string, double> { ["1"] = baseOdds, ["3"] = baseOdds };
        if (extraOdds != null) foreach (var (key, value) in extraOdds) odds[key] = value;
        return new(match.HomeTeam, match.AwayTeam, Now.AddHours(5), odds, "ITALY 1");
    }
}
