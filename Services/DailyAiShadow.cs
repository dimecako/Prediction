using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using Prediction.ML;

namespace Prediction.Services;

public sealed record DailyAiPick(long MatchId, string Fixture, DateTime KickoffUtc,
    string Market, string Pick, string Key, decimal Odds, double? AiScore);

public sealed record DailyAiCapture(DateOnly Date, DateTime CapturedAtUtc, int RequestedCount,
    int EligibleCount, IReadOnlyList<DailyAiPick> Baseline, IReadOnlyList<DailyAiPick> Challenger);

public static class DailyAiShadow
{
    public const string Experiment = "daily-ai-ranking-v1";

    public static DailyAiCapture Capture(IReadOnlyList<Match> matches, IReadOnlyList<BookmakerMatch> offers,
        DateOnly date, DateTime nowUtc, int count, IReadOnlyList<Match> history, Action<string> log)
    {
        if (!DailyWeightedShadow.CanCapture(date, nowUtc) || count is < 1 or > TicketQualityPolicy.MaximumSelections)
            throw new ArgumentException("AI shadow requires a current/future Skopje date, UTC clock and count 1-15.");
        var upcoming = matches.Where(m => m.Result == null).Select(m => new Match
        {
            Id = m.Id, MatchDate = m.MatchDate, HomeTeam = m.HomeTeam, AwayTeam = m.AwayTeam,
            League = m.League, KickoffUtc = m.KickoffUtc,
            PredictionSnapshots = m.PredictionSnapshots.Where(s => s.CapturedAtUtc != default &&
                s.CapturedAtUtc <= nowUtc).ToList()
        }).ToList();
        var asOfHistory = history.Where(m => m.Result != null && m.Result.CollectedAtUtc <= nowUtc)
            .Select(m => new Match
            {
                Id = m.Id, ExternalMatchId = m.ExternalMatchId, MatchDate = m.MatchDate,
                HomeTeam = m.HomeTeam, AwayTeam = m.AwayTeam, League = m.League,
                KickoffUtc = m.KickoffUtc, Result = m.Result,
                PredictionSnapshots = m.PredictionSnapshots.Where(s => s.CapturedAtUtc <= nowUtc).ToList()
            }).ToList();
        var prepared = TicketQualityPolicy.PrepareHistory(asOfHistory, date, log);
        var ranker = MlMatchRanker.TrainFromHistory(prepared) ??
            throw new InvalidOperationException("Insufficient historical data for AI shadow; no comparison saved.");
        var baseline = DailyTicketSelector.Build(upcoming, offers, date, nowUtc, count, leagueOnly: false,
            ranker, TicketQualityPolicy.Calibrate(prepared), requireHistoricalQualification: false);
        if (baseline.Picks.Count == 0 && !baseline.NoSelection)
            throw new InvalidOperationException("AI shadow could not evaluate valid inputs; no comparison saved.");
        var ranked = RankCandidates(baseline.RankedCandidates);
        var challenger = LeagueTicketSelector.SelectAllowedLeagues(ranked, count, p => p.League);
        var capture = new DailyAiCapture(date, nowUtc, count, baseline.Eligible,
            baseline.Picks.Select(FreezePick).ToList(), challenger.Select(FreezePick).ToList());
        Validate(capture);
        return capture;
    }

    public static IReadOnlyList<DailyTicketPick> RankCandidates(IReadOnlyList<DailyTicketPick> candidates)
    {
        bool Supported(DailyTicketPick pick) => pick.Candidate.Market is "1X2" or "BTTS" or "Goals";
        var scored = candidates.Where(Supported).ToList();
        if (scored.Any(p => p.MlProbability is not double score ||
                !double.IsFinite(score) || score is < 0 or > 1))
            throw new InvalidOperationException("AI score missing or invalid for a supported candidate; no comparison saved.");
        var sorted = scored.OrderByDescending(p => p.MlProbability).ToList();
        int index = 0;
        return candidates.Select(p => Supported(p) ? sorted[index++] : p).ToList();
    }

    private static DailyAiPick FreezePick(DailyTicketPick pick) =>
        new(pick.MatchId, pick.Fixture, pick.KickoffUtc, pick.Candidate.Market, pick.Candidate.Pick,
            pick.Candidate.Key, Convert.ToDecimal(pick.Odds), pick.MlProbability);

    internal static FtShadowRun Freeze(DailyAiCapture capture) => new()
    {
        Experiment = Experiment, MatchDate = capture.Date, CapturedAtUtc = capture.CapturedAtUtc,
        RequestedCount = capture.RequestedCount, FrozenJson = JsonSerializer.Serialize(capture)
    };

    public static DailyAiCapture Read(FtShadowRun run)
    {
        var capture = JsonSerializer.Deserialize<DailyAiCapture>(run.FrozenJson) ??
            throw new InvalidDataException($"Empty frozen AI shadow #{run.Id}.");
        if (run.Experiment != Experiment || capture.Date != run.MatchDate ||
            capture.CapturedAtUtc.Ticks / TimeSpan.TicksPerMicrosecond !=
                run.CapturedAtUtc.Ticks / TimeSpan.TicksPerMicrosecond ||
            capture.RequestedCount != run.RequestedCount)
            throw new InvalidDataException($"Inconsistent frozen AI shadow #{run.Id}.");
        Validate(capture);
        return capture;
    }

    private static void Validate(DailyAiCapture capture)
    {
        int count = Math.Min(capture.RequestedCount, capture.EligibleCount);
        if (!DailyWeightedShadow.CanCapture(capture.Date, capture.CapturedAtUtc) ||
            capture.RequestedCount is < 1 or > TicketQualityPolicy.MaximumSelections ||
            capture.Baseline.Count != count || capture.Challenger.Count != count ||
            !ValidArm(capture.Baseline) || !ValidArm(capture.Challenger) ||
            capture.Baseline.Join(capture.Challenger, p => p.MatchId, p => p.MatchId,
                (baseline, challenger) => baseline != challenger).Any(different => different))
            throw new InvalidDataException("Invalid AI shadow: expected equal counts and identical shared selections.");

        bool ValidArm(IReadOnlyList<DailyAiPick> picks) =>
            picks.DistinctBy(p => p.MatchId).Count() == picks.Count &&
            picks.All(p => p.MatchId > 0 && p.KickoffUtc.Kind == DateTimeKind.Utc &&
                p.KickoffUtc > capture.CapturedAtUtc && p.Odds > 1 &&
                TicketQualityPolicy.IsAllowedDaily(new(p.Market, p.Pick, p.Key, "")) &&
                (p.Market == "Combo" ? p.AiScore == null :
                    p.AiScore is double score && double.IsFinite(score) && score is >= 0 and <= 1));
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

    public static DailyWeightedReport Analyze(IEnumerable<DailyAiCapture> captures,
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

    private static TicketSettlement Settle(DateOnly date, IReadOnlyList<DailyAiPick> picks,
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
