using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using Prediction.ML;

namespace Prediction.Services;

public sealed record DailyWeightedPick(long MatchId, string Fixture, DateTime KickoffUtc,
    string Market, string Pick, string Key, decimal Odds, double Agreement, double WeightedSupport);

public sealed record DailyWeightedCapture(DateOnly Date, DateTime CapturedAtUtc, int RequestedCount,
    int EligibleCount, IReadOnlyList<SourceMarketWeight> Weights,
    IReadOnlyList<DailyWeightedPick> Baseline, IReadOnlyList<DailyWeightedPick> Challenger);

public sealed record DailyWeightedDay(DateOnly Date, int RequestedCount, TicketSettlement? Baseline,
    TicketSettlement? Challenger, IReadOnlyList<SettledSelection> Removed, IReadOnlyList<SettledSelection> Added);

public sealed record DailyWeightedReport(IReadOnlyList<DailyWeightedDay> Days)
{
    public IEnumerable<TicketSettlement> Baseline => Days.Select(day => day.Baseline).OfType<TicketSettlement>();
    public IEnumerable<TicketSettlement> Challenger => Days.Select(day => day.Challenger).OfType<TicketSettlement>();
    public IEnumerable<SettledSelection> Removed => Days.SelectMany(day => day.Removed);
    public IEnumerable<SettledSelection> Added => Days.SelectMany(day => day.Added);
}

public static class DailyWeightedShadow
{
    public const string Experiment = "daily-weighted-source-v1";

    public static bool CanCapture(DateOnly date, DateTime nowUtc) =>
        nowUtc.Kind == DateTimeKind.Utc &&
        date >= DailyRunPlan.Today(new DateTimeOffset(nowUtc));

    public static DailyWeightedCapture Capture(IReadOnlyList<Match> matches, IReadOnlyList<BookmakerMatch> offers,
        DateOnly date, DateTime nowUtc, int count, IReadOnlyList<Match> history, Action<string> log)
    {
        if (!CanCapture(date, nowUtc) || count is < 1 or > TicketQualityPolicy.MaximumSelections)
            throw new ArgumentException("Weighted shadow requires a current/future Skopje date, UTC clock and count 1-15.");
        var upcoming = matches.Where(m => m.Result == null).Select(m => new Match
        {
            Id = m.Id, MatchDate = m.MatchDate, HomeTeam = m.HomeTeam, AwayTeam = m.AwayTeam,
            League = m.League, KickoffUtc = m.KickoffUtc,
            PredictionSnapshots = m.PredictionSnapshots.Where(s => s.CapturedAtUtc != default &&
                s.CapturedAtUtc <= nowUtc).ToList()
        }).ToList();
        var prepared = TicketQualityPolicy.PrepareHistory(history, date, log);
        var weights = WeightedConsensusCalculator.BuildDailyWeights(prepared, date);
        var baseline = DailyTicketSelector.Build(upcoming, offers, date, nowUtc, count, leagueOnly: false,
            MlMatchRanker.TrainFromHistory(prepared), TicketQualityPolicy.Calibrate(prepared),
            requireHistoricalQualification: false);
        if (baseline.Picks.Count == 0 && !baseline.NoSelection)
            throw new InvalidOperationException("Weighted shadow could not evaluate valid inputs; no comparison saved.");
        var byMatch = upcoming.ToDictionary(m => m.Id);
        return Compare(date, nowUtc, count, baseline, weights, byMatch);
    }

    private static DailyWeightedCapture Compare(DateOnly date, DateTime nowUtc, int count,
        DailyTicketSelection baseline, IReadOnlyList<SourceMarketWeight> weights, IReadOnlyDictionary<long, Match> matches)
    {
        var bySource = weights.GroupBy(w => w.Source, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToDictionary(w => w.Market, w => w.Weight),
                StringComparer.OrdinalIgnoreCase);
        var support = baseline.RankedCandidates.ToDictionary(p => p.MatchId,
            p => Support(matches[p.MatchId], p.Candidate, bySource));
        var ranked = DailyTicketSelector.Rank(baseline.RankedCandidates, pick => support[pick.MatchId]);
        var challenger = LeagueTicketSelector.SelectAllowedLeagues(ranked, count, p => p.League);
        var capture = new DailyWeightedCapture(date, nowUtc, count, baseline.Eligible, weights,
            baseline.Picks.Select(Freeze).ToList(), challenger.Select(Freeze).ToList());
        Validate(capture);
        return capture;

        DailyWeightedPick Freeze(DailyTicketPick pick) =>
            new(pick.MatchId, pick.Fixture, pick.KickoffUtc, pick.Candidate.Market, pick.Candidate.Pick,
                pick.Candidate.Key, Convert.ToDecimal(pick.Odds), pick.Agreement, support[pick.MatchId]);
    }

    private static double Support(Match match, TicketCandidate candidate,
        IReadOnlyDictionary<string, Dictionary<ConsensusMarket, double>> weights)
    {
        var snapshots = CalibrationAnalyzer.LatestPerSource(match);
        double Share(ConsensusMarket market, string pick)
        {
            double matching = 0, total = 0;
            foreach (var snapshot in snapshots)
            {
                string? vote = market switch
                {
                    ConsensusMarket.Result when snapshot.PredictedResult is "1" or "X" or "2" => snapshot.PredictedResult,
                    ConsensusMarket.Btts when snapshot.Btts is "YES" or "NO" => snapshot.Btts,
                    ConsensusMarket.Goals => ProductionConsensusAggregator.NormalizeGoalsTo25(snapshot.Goals),
                    _ => null
                };
                if (vote == null)
                    continue;
                double weight = weights.TryGetValue(snapshot.Source.Trim(), out var source)
                    ? source.GetValueOrDefault(market, 0.5) : 0.5;
                total += weight;
                if (vote == pick)
                    matching += weight;
            }
            return total > 0 ? matching / total : 0;
        }

        return candidate.Market switch
        {
            "1X2" => Share(ConsensusMarket.Result, candidate.Pick),
            "BTTS" => Share(ConsensusMarket.Btts, candidate.Pick),
            "Goals" => Share(ConsensusMarket.Goals, candidate.Pick),
            "Combo" when candidate.Pick == "BTTS & 3+" =>
                Math.Min(Share(ConsensusMarket.Btts, "YES"), Share(ConsensusMarket.Goals, "O2.5")),
            "Combo" when candidate.Pick is "1 & T1 2+" or "2 & T2 2+" =>
                Share(ConsensusMarket.Result, candidate.Pick[..1]),
            "Combo" when TicketQualityPolicy.IsWinnerGoals(candidate) =>
                Math.Min(Share(ConsensusMarket.Result, candidate.Pick[..1]),
                    TicketMarkets.BinarySignal(match, "Goals") is { } goal
                        ? Share(ConsensusMarket.Goals, goal.Pick) : 0),
            _ => throw new ArgumentException("Unsupported weighted Daily selection.", nameof(candidate))
        };
    }

    internal static FtShadowRun Freeze(DailyWeightedCapture capture) => new()
    {
        Experiment = Experiment, MatchDate = capture.Date, CapturedAtUtc = capture.CapturedAtUtc,
        RequestedCount = capture.RequestedCount, FrozenJson = JsonSerializer.Serialize(capture)
    };

    public static DailyWeightedCapture Read(FtShadowRun run)
    {
        var capture = JsonSerializer.Deserialize<DailyWeightedCapture>(run.FrozenJson) ??
            throw new InvalidDataException($"Empty frozen weighted shadow #{run.Id}.");
        if (run.Experiment != Experiment || capture.Date != run.MatchDate ||
            capture.CapturedAtUtc.Ticks / TimeSpan.TicksPerMicrosecond !=
                run.CapturedAtUtc.Ticks / TimeSpan.TicksPerMicrosecond ||
            capture.RequestedCount != run.RequestedCount)
            throw new InvalidDataException($"Inconsistent frozen weighted shadow #{run.Id}.");
        Validate(capture);
        return capture;
    }

    private static void Validate(DailyWeightedCapture capture)
    {
        int count = Math.Min(capture.RequestedCount, capture.EligibleCount);
        if (!CanCapture(capture.Date, capture.CapturedAtUtc) ||
            capture.RequestedCount is < 1 or > TicketQualityPolicy.MaximumSelections ||
            capture.Baseline.Count != count || capture.Challenger.Count != count ||
            !ValidArm(capture.Baseline) || !ValidArm(capture.Challenger) ||
            capture.Baseline.Join(capture.Challenger, p => p.MatchId, p => p.MatchId,
                (baseline, challenger) => baseline != challenger).Any(different => different))
            throw new InvalidDataException("Invalid weighted shadow: expected equal counts and identical shared selections.");

        bool ValidArm(IReadOnlyList<DailyWeightedPick> picks) =>
            picks.DistinctBy(p => p.MatchId).Count() == picks.Count &&
            picks.All(p => p.MatchId > 0 && p.KickoffUtc.Kind == DateTimeKind.Utc &&
                p.KickoffUtc > capture.CapturedAtUtc && p.Odds > 1 &&
                TicketQualityPolicy.IsAllowedDaily(new(p.Market, p.Pick, p.Key, "")));
    }

    public static async Task<DailyWeightedReport> LoadReportAsync(FootballDbContext db, DateOnly from, DateOnly to,
        CancellationToken ct = default)
    {
        var records = await db.FtShadowRuns.AsNoTracking().Where(r =>
                r.Experiment == Experiment && r.MatchDate >= from && r.MatchDate <= to)
            .OrderBy(r => r.MatchDate).ToListAsync(ct);
        var captures = records.Select(Read).ToList();
        var ids = captures.SelectMany(c => c.Baseline.Concat(c.Challenger))
            .Select(p => p.MatchId).Distinct().ToList();
        var results = await db.MatchResults.AsNoTracking().Where(r => ids.Contains(r.MatchId))
            .ToDictionaryAsync(r => r.MatchId, ct);
        return Analyze(captures, results);
    }

    public static DailyWeightedReport Analyze(IEnumerable<DailyWeightedCapture> captures,
        IReadOnlyDictionary<long, MatchResult> results) =>
        new(captures.Select(capture =>
        {
            if (capture.Baseline.Count == 0)
                return new DailyWeightedDay(capture.Date, capture.RequestedCount, null, null, [], []);
            var before = Settle(capture.Date, capture.Baseline, results);
            var after = Settle(capture.Date, capture.Challenger, results);
            return new DailyWeightedDay(capture.Date, capture.RequestedCount, before, after,
                before.Selections.ExceptBy(after.Selections.Select(p => p.Selection.MatchId), p => p.Selection.MatchId).ToList(),
                after.Selections.ExceptBy(before.Selections.Select(p => p.Selection.MatchId), p => p.Selection.MatchId).ToList());
        }).ToList());

    public static void WriteReport(IReadOnlyList<DailyWeightedCapture> captures,
        IReadOnlyDictionary<long, MatchResult> results, Action<string> log) =>
        WriteReport(Analyze(captures, results), log);

    public static void WriteReport(DailyWeightedReport report, Action<string> log)
    {
        log("[DAILY-WEIGHTED] SIMULATION ONLY. Both arms use the same eligible picks, count and frozen prices; active tickets are unchanged.");
        foreach (var day in report.Days)
        {
            if (day.Baseline is not { } before || day.Challenger is not { } after)
            {
                log($"[DAILY-WEIGHTED-DAY] {day.Date:yyyy-MM-dd} | no eligible selections in either arm");
                continue;
            }
            log($"[DAILY-WEIGHTED-DAY] {day.Date:yyyy-MM-dd} | picks={before.Selections.Count}/{day.RequestedCount} " +
                $"| replaced={day.Removed.Count} | baseline={before.Status} odds={before.CombinedOdds:F4} " +
                $"| weighted={after.Status} odds={after.CombinedOdds:F4}");
        }
        log($"[DAILY-WEIGHTED] Captured days={report.Days.Count} | without a ticket={report.Days.Count(day => day.Baseline == null)}");
        PrintArm("baseline", report.Baseline.ToList());
        PrintArm("weighted", report.Challenger.ToList());
        PrintSwaps("removed", report.Removed.ToList());
        PrintSwaps("added", report.Added.ToList());
        log("[DAILY-WEIGHTED] Pending tickets are excluded from accumulator ROI; weighted support is not a win probability.");

        void PrintArm(string name, List<TicketSettlement> rows)
        {
            var total = TicketPerformanceAnalyzer.Summarize(rows);
            int settled = total.Won + total.Lost;
            log($"[DAILY-WEIGHTED {name}] Tickets={total.Total} Won={total.Won} Lost={total.Lost} Pending={total.Pending} " +
                $"| hit rate={(settled > 0 ? ((double)total.Won / settled).ToString("P1") : "n/a")} " +
                $"| avg odds={(rows.Count > 0 ? rows.Average(r => r.CombinedOdds).ToString("F4") : "n/a")} " +
                $"| profit={total.Profit:F2} | accumulator ROI={total.Roi?.ToString("P1") ?? "n/a"}");
        }

        void PrintSwaps(string name, List<SettledSelection> picks)
        {
            int won = picks.Count(p => p.Correct == true), lost = picks.Count(p => p.Correct == false);
            log($"[DAILY-WEIGHTED {name}] Picks={picks.Count} Won={won} Lost={lost} Pending={picks.Count - won - lost} " +
                $"| hit rate={(won + lost > 0 ? ((double)won / (won + lost)).ToString("P1") : "n/a")}");
        }
    }

    private static TicketSettlement Settle(DateOnly date, IReadOnlyList<DailyWeightedPick> picks,
        IReadOnlyDictionary<long, MatchResult> results) =>
        TicketPerformanceAnalyzer.Settle(new SimulatedTicket
        {
            MatchDate = date,
            Selections = picks.Select((p, index) => new SimulatedTicketSelection
            {
                MatchId = p.MatchId, Fixture = p.Fixture, Position = index + 1,
                Market = p.Market, Pick = p.Pick, CalibrationKey = p.Key, Odds = p.Odds
            }).ToList()
        }, results);
}
