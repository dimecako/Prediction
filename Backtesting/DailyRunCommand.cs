using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using Prediction.Infrastructure;
using Prediction.Services;

public partial class Program
{
    private static async Task RunDailyAutomationAsync(string[] args)
    {
        var date = DailyRunPlan.Today(DateTimeOffset.UtcNow);
        int count = TicketDefaultCount;
        if (args.Length > 3 ||
            (args.Length > 1 && !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) ||
            (args.Length > 2 && (!int.TryParse(args[2], out count) || count is < 1 or > TicketQualityPolicy.MaximumSelections)))
        {
            Console.Error.WriteLine("[DAILY-RUN] Use: daily-run [yyyy-MM-dd] [count 1-15]. Default date: Europe/Skopje today.");
            CommandExecution.Fail();
            return;
        }

        string? connection = Environment.GetEnvironmentVariable("ConnectionStrings__FootballDb");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings__FootballDb is not configured.");

        await using var runLock = await DailyRunLock.TryAcquireAsync(connection);
        if (runLock == null)
        {
            Console.Error.WriteLine("[DAILY-RUN] Another daily-run holds the database lock; no steps executed. Retry later.");
            CommandExecution.Fail();
            return;
        }

        Console.WriteLine($"[DAILY-RUN] Starting {date:yyyy-MM-dd}; count={count}; no Excel import, build or migrations.");
        var checkpoint = await DailyRunCheckpoint.LoadAsync(
            Environment.GetEnvironmentVariable("DAILY_CHECKPOINT_FILE") ??
                Path.Combine(".automation", "daily-checkpoints", $"{date:yyyy-MM-dd}.json"), date, count,
            Environment.GetEnvironmentVariable("DAILY_CHECKPOINT_REVISION") ?? "local", Console.WriteLine);
        bool reserved = Environment.GetEnvironmentVariable("DAILY_CHECKPOINT_ATTEMPT_RESERVED") == "true";
        bool unlimitedAttempts =
            Environment.GetEnvironmentVariable("DAILY_CHECKPOINT_ATTEMPTS_UNLIMITED") == "true";
        if (reserved ? checkpoint.Attempts < 1 ||
                       (!unlimitedAttempts && checkpoint.Attempts > DailyRunCheckpoint.MaximumAttempts)
                     : !await checkpoint.TryBeginAttemptAsync(enforceLimit: false))
        {
            Console.Error.WriteLine(unlimitedAttempts
                ? "[DAILY-RUN] Reserved manual attempt is invalid."
                : "[DAILY-RUN] No attempt available; maximum three automatic attempts per date.");
            CommandExecution.Fail();
            return;
        }
        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        var oldestResultDate = date.AddDays(-2);
        var failed = new List<string>();
        IReadOnlyList<DateOnly> pendingDates = [];
        try
        {
            var tickets = await db.SimulatedTickets.AsNoTracking()
                .Where(x => x.MatchDate >= oldestResultDate && x.MatchDate < date)
                .Include(x => x.Selections).ToListAsync();
            var shadowRecords = await db.FtShadowRuns.AsNoTracking()
                .Where(r => (r.Experiment == FtShadowEvaluation.Experiment ||
                    r.Experiment == DailyWeightedShadow.Experiment ||
                    r.Experiment == DailyAiShadow.Experiment) &&
                    r.MatchDate >= oldestResultDate && r.MatchDate < date).ToListAsync();
            var shadowRuns = shadowRecords.Where(r => r.Experiment == FtShadowEvaluation.Experiment)
                .Select(FtShadowEvaluation.Read).ToList();
            var weightedRuns = shadowRecords.Where(r => r.Experiment == DailyWeightedShadow.Experiment)
                .Select(DailyWeightedShadow.Read).ToList();
            var aiRuns = shadowRecords.Where(r => r.Experiment == DailyAiShadow.Experiment)
                .Select(DailyAiShadow.Read).ToList();
            var matchIds = tickets.SelectMany(x => x.Selections).Select(x => x.MatchId)
                .Concat(shadowRuns.SelectMany(r => r.Fixtures).Select(f => f.MatchId))
                .Concat(weightedRuns.SelectMany(r => r.Baseline.Concat(r.Challenger)).Select(p => p.MatchId))
                .Concat(aiRuns.SelectMany(r => r.Baseline.Concat(r.Challenger)).Select(p => p.MatchId))
                .Distinct().ToList();
            var results = await db.MatchResults.AsNoTracking()
                .Where(x => matchIds.Contains(x.MatchId)).ToDictionaryAsync(x => x.MatchId);
            pendingDates = DailyRunPlan.PendingDates(tickets, results, date)
                .Concat(DailyRunPlan.PendingShadowDates(shadowRuns, results, date))
                .Concat(DailyRunPlan.PendingWeightedDates(weightedRuns, results, date))
                .Concat(DailyRunPlan.PendingAiDates(aiRuns, results, date)).Distinct().Order().ToList();
        }
        catch (Exception ex)
        {
            failed.Add("Discover pending past results");
            Console.Error.WriteLine($"[DAILY-RUN] Past result discovery failed ({ex.GetType().Name}); continuing target work.");
        }
        Console.WriteLine($"[DAILY-RUN] Collecting yesterday ({date.AddDays(-1):yyyy-MM-dd}); " +
            $"also checking {oldestResultDate:yyyy-MM-dd} only if it has Pending selections (including lost accumulators). " +
            "Older dates are excluded.");
        DateOnly dayBefore = date.AddDays(-2);
        bool includeDayBefore = pendingDates.Contains(dayBefore) || checkpoint.IncludesDayBefore;
        await checkpoint.SetPlanAsync(includeDayBefore);
        var steps = DailyRunPlan.Build(date, count,
            includeDayBefore ? pendingDates.Append(dayBefore) : pendingDates);
        var collection = steps.Single(step => step.Name == "Collect target predictions");
        if (!reserved && checkpoint.IsCompleted(collection))
        {
            var storedPredictions = await db.Matches.AsNoTracking()
                .Where(match => match.MatchDate == date && match.PredictionSnapshots.Any())
                .Select(match => match.League).ToListAsync();
            if (!storedPredictions.Any(LeagueTicketSelector.IsAllowedLeague))
            {
                await checkpoint.InvalidateAsync(collection);
                Console.WriteLine("[DAILY-RUN] No allowed stored predictions for target date; retrying collection.");
            }
        }
        var history = new DailyRunHistory(date);
        foreach (var step in steps)
        {
            // A lost connection also loses the advisory lock: stop before any further writes.
            await runLock.CheckAsync();
            if (!step.IsReport && checkpoint.IsCompleted(step))
            {
                Console.WriteLine($"[DAILY-RUN] SKIP {step.Name}; already completed.");
                continue;
            }
            string? mode = DailyRunPlan.TicketMode(step);
            if (mode != null && await TicketLedger.FindForDateModeAsync(db, date, mode) != null)
            {
                await checkpoint.MarkCompletedAsync(step);
                Console.WriteLine($"[DAILY-RUN] SKIP {step.Name}; frozen ticket already exists for date and mode.");
                continue;
            }
            if (!await DailyRunPlan.ExecuteStepAsync(step, checkpoint,
                () => CommandExecution.RunAsync(() => ExecuteCommandAsync(step.Args, history), automation: true),
                Console.WriteLine, Console.Error.WriteLine))
                failed.Add(step.Name);
        }
        await runLock.CheckAsync();
        if (failed.Count > 0)
        {
            Console.Error.WriteLine($"[DAILY-RUN] Completed with {failed.Count} failed steps: {string.Join(", ", failed)}");
            CommandExecution.Fail();
        }
        else
            Console.WriteLine("[DAILY-RUN] All steps completed successfully.");
    }

    private static Task<List<Match>> LoadTicketHistoryAsync(
        FootballDbContext db, DateOnly date, DailyRunHistory? history, bool splitQuery = false)
    {
        async Task<List<Match>> LoadAsync()
        {
            var query = db.Matches.AsNoTracking()
                .Where(m => m.MatchDate < date && m.Result != null)
                .Include(m => m.Result).Include(m => m.PredictionSnapshots);
            return await (splitQuery ? query.AsSplitQuery() : query).ToListAsync();
        }

        return history == null ? LoadAsync() : history.GetAsync(date, LoadAsync);
    }
}

namespace Prediction.Services
{
    public sealed class DailyRunHistory(DateOnly date)
    {
        private List<Match>? matches;

        public async Task<List<Match>> GetAsync(DateOnly target, Func<Task<List<Match>>> load)
        {
            if (target != date)
                throw new InvalidOperationException("Daily-run history belongs to a different target date.");
            if (matches == null)
            {
                matches = await load();
                Console.WriteLine($"[DAILY-RUN] Loaded historical matches once: {matches.Count}.");
            }
            else
                Console.WriteLine($"[DAILY-RUN] Reusing historical matches: {matches.Count}.");
            return matches;
        }
    }

    public sealed record DailyRunStep(string Name, string[] Args, IReadOnlyList<string> Dependencies)
    {
        public DailyRunStep(string name, string[] args) : this(name, args, []) { }

        public bool IsReport => Args.Length > 0 &&
            Args[0] is "ticket-report" or "ticket-ft-shadow-report" or "daily-weighted-shadow-report" or "daily-ai-shadow-report";
        public string? ReportPrerequisiteState { get; init; }
        public string CheckpointKey => string.Join("\u001f", new[] { Name }.Concat(Args)) +
            (ReportPrerequisiteState == null ? "" : $"\u001freport-prerequisites:{ReportPrerequisiteState}");
    }

    public static class DailyRunPlan
    {
        public static async Task<bool> ExecuteStepAsync(DailyRunStep step, DailyRunCheckpoint checkpoint,
            Func<Task<int>> execute, Action<string> log, Action<string> error)
        {
            string[] pendingDependencies = step.Dependencies
                .Where(key => !checkpoint.IsCompleted(key)).ToArray();
            // A report checkpoint describes the data readiness it actually displayed, not later recovery.
            var completionStep = step.IsReport
                ? step with { ReportPrerequisiteState = string.Concat(step.Dependencies
                    .Select(key => checkpoint.IsCompleted(key) ? "1" : "0")) }
                : step;
            if (pendingDependencies.Length == 0 && checkpoint.IsCompleted(completionStep))
            {
                log($"[DAILY-RUN] SKIP {step.Name}; already completed.");
                return true;
            }
            if (pendingDependencies.Length > 0)
            {
                if (!step.IsReport)
                {
                    error($"[DAILY-RUN] DEFERRED {step.Name}; prerequisite step(s) did not complete: " +
                        string.Join(", ", pendingDependencies));
                    return false;
                }
                error($"[DAILY-RUN] WARNING {step.Name}; stored-data view; preceding steps incomplete: " +
                    string.Join(", ", pendingDependencies));
            }

            log($"[DAILY-RUN] START {step.Name}");
            int status = await execute();
            if (status != 0)
            {
                error($"[DAILY-RUN] FAILED {step.Name} (exit {status}); continuing remaining independent steps.");
                return false;
            }
            await checkpoint.MarkCompletedAsync(completionStep);
            log($"[DAILY-RUN] OK {step.Name}");
            return pendingDependencies.Length == 0;
        }

        public static string? TicketMode(DailyRunStep step) => step.Name switch
        {
            "ticket" => "value",
            "ticket safe" => "safe",
            "ai-rank" => "ml",
            "ai-rank safe" => "ml-safe",
            "ai-rank safe league" => "ml-league-safe",
            "daily-ticket" => "daily",
            "daily-ticket-league" => "daily-league",
            "daily-ticket-short" => "daily-short",
            "ticket-ft-combos" => "ft-combos",
            "ticket-1-3p3+" => "1-3p3+",
            "ticket-1-3p3+ safe" => "1-3p3+-safe",
            "fixed auto source and AI" => "fixed-auto",
            _ => null
        };

        public static bool CheckSourceCoverage(IEnumerable<(string Source, int Rows)> sources,
            Action<string> log)
        {
            bool success = true;
            foreach (var (source, rows) in sources)
            {
                log($"[DAILY-RUN] Prediction source {source}: {rows} rows.");
                if (rows == 0)
                {
                    success = false;
                    log($"[DAILY-RUN] FAILED source {source}: empty response; provider may be unavailable or incomplete.");
                }
            }
            return success;
        }

        public static DateOnly Today(DateTimeOffset now) =>
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now,
                TimeZoneInfo.FindSystemTimeZoneById("Europe/Skopje")).DateTime);

        public static IReadOnlyList<DateOnly> PendingDates(IEnumerable<SimulatedTicket> tickets,
            IReadOnlyDictionary<long, MatchResult> results, DateOnly target) =>
            tickets.Where(t => t.MatchDate >= target.AddDays(-2) && t.MatchDate < target && t.Selections.Any(s =>
                !results.TryGetValue(s.MatchId, out var result) ||
                !TicketMarkets.IsCorrect(new(s.Market, s.Pick, s.CalibrationKey, ""),
                    result, allowFinalOnlyLoss: true).HasValue))
                .Select(t => t.MatchDate).Distinct().Order().ToList();

        public static IReadOnlyList<DateOnly> PendingShadowDates(IEnumerable<FtShadowCapture> captures,
            IReadOnlyDictionary<long, MatchResult> results, DateOnly target) =>
            captures.Where(r => r.Date >= target.AddDays(-2) && r.Date < target &&
                r.Fixtures.Any(f => f.Offers.Count > 0 && !results.ContainsKey(f.MatchId)))
                .Select(r => r.Date).Distinct().Order().ToList();

        public static IReadOnlyList<DateOnly> PendingWeightedDates(IEnumerable<DailyWeightedCapture> captures,
            IReadOnlyDictionary<long, MatchResult> results, DateOnly target) =>
            captures.Where(r => r.Date >= target.AddDays(-2) && r.Date < target &&
                r.Baseline.Concat(r.Challenger).Any(p => !results.ContainsKey(p.MatchId)))
                .Select(r => r.Date).Distinct().Order().ToList();

        public static IReadOnlyList<DateOnly> PendingAiDates(IEnumerable<DailyAiCapture> captures,
            IReadOnlyDictionary<long, MatchResult> results, DateOnly target) =>
            captures.Where(r => r.Date >= target.AddDays(-2) && r.Date < target &&
                r.Baseline.Concat(r.Challenger).Any(p => !results.ContainsKey(p.MatchId)))
                .Select(r => r.Date).Distinct().Order().ToList();

        public static IReadOnlyList<DailyRunStep> Build(DateOnly date, int count,
            IEnumerable<DateOnly> pendingDates)
        {
            var steps = new List<DailyRunStep>();
            var yesterday = date.AddDays(-1);
            var dayBeforeYesterday = date.AddDays(-2);
            var resultDates = new List<DateOnly> { yesterday };
            if (pendingDates.Contains(dayBeforeYesterday))
                resultDates.Add(dayBeforeYesterday);
            foreach (var resultDate in resultDates)
            {
                string old = resultDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var collectResults = new DailyRunStep($"Collect recent results {old}", ["collect-results", old]);
                steps.Add(collectResults);
                steps.Add(new($"Report past tickets {old}", ["ticket-report", old, old],
                    [collectResults.CheckpointKey]));
            }
            string target = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string size = count.ToString(CultureInfo.InvariantCulture);
            var collectPredictions = new DailyRunStep("Collect target predictions", [target]);
            steps.Add(collectPredictions);
            var ticketSteps = new DailyRunStep[]
            {
                new("daily-ticket", ["daily-ticket", target, size]),
                new("fixed auto source and AI", ["daily-fixed-auto", target, count.ToString(CultureInfo.InvariantCulture)]),
                new("ticket-ft-combos", ["ticket-ft-combos", target, size])
            };
            steps.AddRange(ticketSteps);
            var shadow = new DailyRunStep("Capture paired FT shadow", ["ticket-ft-shadow", target, size]);
            var weighted = new DailyRunStep("Capture weighted Daily shadow", ["daily-weighted-shadow", target, size],
                [collectPredictions.CheckpointKey]);
            var ai = new DailyRunStep("Capture AI Daily shadow", ["daily-ai-shadow", target, size],
                [collectPredictions.CheckpointKey]);
            steps.Add(shadow);
            steps.Add(weighted);
            steps.Add(ai);
            steps.Add(new("Target ticket report", ["ticket-report", target, target],
                ticketSteps.Select(step => step.CheckpointKey).Prepend(collectPredictions.CheckpointKey).ToArray()));
            var recentResults = steps.Where(s => s.Args[0] == "collect-results").Select(s => s.CheckpointKey).ToArray();
            steps.Add(new("Report weighted Daily shadow", ["daily-weighted-shadow-report"],
                [..recentResults, weighted.CheckpointKey]));
            steps.Add(new("Report AI Daily shadow", ["daily-ai-shadow-report"],
                [..recentResults, ai.CheckpointKey]));
            steps.Add(new("Report paired FT shadow", ["ticket-ft-shadow-report"],
                [..recentResults, shadow.CheckpointKey]));
            return steps;
        }
    }
}
