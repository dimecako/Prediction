using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using Prediction.Infrastructure;
using Prediction.Services;

public partial class Program
{
    private static async Task RunDailyWeightedShadowAsync(string[] args, DailyRunHistory? history)
    {
        int count = TicketDefaultCount;
        if (args.Length is < 2 or > 3 ||
            !DateOnly.TryParseExact(args[1], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            (args.Length == 3 && (!int.TryParse(args[2], out count) ||
                count is < 1 or > TicketQualityPolicy.MaximumSelections)))
        {
            Console.Error.WriteLine("[DAILY-WEIGHTED] Use: daily-weighted-shadow yyyy-MM-dd [count 1-15].");
            CommandExecution.Fail();
            return;
        }

        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        var existing = await FtShadowEvaluation.FindAsync(db, date, DailyWeightedShadow.Experiment);
        if (existing != null)
        {
            var frozen = DailyWeightedShadow.Read(existing);
            Console.WriteLine($"[DAILY-WEIGHTED] Reusing frozen #{existing.Id} for {frozen.Date:yyyy-MM-dd}; count={frozen.RequestedCount}. No prices fetched.");
            return;
        }
        if (!DailyWeightedShadow.CanCapture(date, DateTime.UtcNow))
        {
            if (CommandExecution.IsAutomation)
            {
                Console.WriteLine("[DAILY-WEIGHTED] Skipped historical date; prospective captures cannot be backfilled.");
                return;
            }
            Console.Error.WriteLine("[DAILY-WEIGHTED] No backfill: new captures require a current/future Skopje date.");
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
            Console.Error.WriteLine($"[DAILY-WEIGHTED] Bookmaker offer unavailable: {ex.Message}. No comparison saved.");
            CommandExecution.Fail();
            return;
        }

        var capture = DailyWeightedShadow.Capture(matches, offers, date, DateTime.UtcNow, count, training, Console.WriteLine);
        var saved = await FtShadowEvaluation.SaveFrozenAsync(db, DailyWeightedShadow.Freeze(capture));
        Console.WriteLine($"[DAILY-WEIGHTED] #{saved.Run.Id} {(saved.Created ? "saved" : "already frozen")}; no active ticket created/modified.");
        DailyWeightedShadow.WriteReport([DailyWeightedShadow.Read(saved.Run)],
            new Dictionary<long, MatchResult>(), Console.WriteLine);
    }

    private static async Task RunDailyWeightedShadowReportAsync(string[] args)
    {
        if (!TryReportDates(args, out var from, out var to))
            return;
        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        DailyWeightedShadow.WriteReport(await DailyWeightedShadow.LoadReportAsync(db, from, to), Console.WriteLine);
    }
}
