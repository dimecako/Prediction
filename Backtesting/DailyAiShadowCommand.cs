using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using Prediction.Infrastructure;
using Prediction.Services;

public partial class Program
{
    private static async Task RunDailyAiShadowAsync(string[] args, DailyRunHistory? history)
    {
        int count = TicketDefaultCount;
        if (args.Length is < 2 or > 3 ||
            !DateOnly.TryParseExact(args[1], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            (args.Length == 3 && (!int.TryParse(args[2], out count) ||
                count is < 1 or > TicketQualityPolicy.MaximumSelections)))
        {
            Console.Error.WriteLine("[DAILY-AI] Use: daily-ai-shadow yyyy-MM-dd [count 1-15].");
            CommandExecution.Fail();
            return;
        }

        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        var existing = await FtShadowEvaluation.FindAsync(db, date, DailyAiShadow.Experiment);
        if (existing != null)
        {
            var frozen = DailyAiShadow.Read(existing);
            Console.WriteLine($"[DAILY-AI] Reusing frozen #{existing.Id} for {frozen.Date:yyyy-MM-dd}; count={frozen.RequestedCount}. No prices fetched.");
            return;
        }
        if (!DailyWeightedShadow.CanCapture(date, DateTime.UtcNow))
        {
            if (CommandExecution.IsAutomation)
            {
                Console.WriteLine("[DAILY-AI] Skipped historical date; prospective captures cannot be backfilled.");
                return;
            }
            Console.Error.WriteLine("[DAILY-AI] No backfill: new captures require a current/future Skopje date.");
            CommandExecution.Fail();
            return;
        }

        var matches = await db.Matches.AsNoTracking().Where(m => m.MatchDate == date)
            .Include(m => m.Result).Include(m => m.PredictionSnapshots).ToListAsync();
        var training = await LoadTicketHistoryAsync(db, date, history, splitQuery: true);
        IReadOnlyList<BookmakerMatch> offers;
        try
        {
            offers = await MaxbetOddsProvider.FetchAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            Console.Error.WriteLine($"[DAILY-AI] Bookmaker offer unavailable: {ex.Message}. No comparison saved.");
            CommandExecution.Fail();
            return;
        }

        var capture = DailyAiShadow.Capture(matches, offers, date, DateTime.UtcNow, count, training, Console.WriteLine);
        var saved = await FtShadowEvaluation.SaveFrozenAsync(db, DailyAiShadow.Freeze(capture));
        Console.WriteLine($"[DAILY-AI] #{saved.Run.Id} {(saved.Created ? "saved" : "already frozen")}; no active ticket created/modified.");
        PrintDailyAiReport(DailyAiShadow.Analyze([DailyAiShadow.Read(saved.Run)], new Dictionary<long, MatchResult>()));
    }

    private static async Task RunDailyAiShadowReportAsync(string[] args)
    {
        if (!TryReportDates(args, out var from, out var to))
            return;
        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        PrintDailyAiReport(await DailyAiShadow.LoadReportAsync(db, from, to));
    }

    private static void PrintDailyAiReport(DailyWeightedReport report)
    {
        Console.WriteLine("[DAILY-AI] SIMULATION ONLY. AI scores are uncalibrated; active tickets are unchanged.");
        foreach (var day in report.Days)
            Console.WriteLine($"[DAILY-AI-DAY] {day.Date:yyyy-MM-dd} | picks={day.Baseline?.Selections.Count ?? 0}/{day.RequestedCount} " +
                $"| replaced={day.Removed.Count} | baseline={day.Baseline?.Status.ToString() ?? "no selection"} " +
                $"| AI={day.Challenger?.Status.ToString() ?? "no selection"}");
        Console.WriteLine($"[DAILY-AI] Captured days={report.Days.Count}");
    }
}
