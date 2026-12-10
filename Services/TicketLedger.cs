using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Prediction.Data;
using Prediction.Entities;

namespace Prediction.Services;

public static class TicketLedger
{
    public static Task<SimulatedTicket?> FindForDateModeAsync(
        FootballDbContext db, DateOnly date, string mode)
    {
        // The league-safe AI variant previously used the daily-league-safe name.
        string alternateMode = mode switch
        {
            "ml-league-safe" => "daily-league-safe",
            "daily-league-safe" => "ml-league-safe",
            _ => mode
        };
        return db.SimulatedTickets.AsNoTracking().Include(x => x.Selections)
            .Where(x => x.MatchDate == date && (x.Mode == mode || x.Mode == alternateMode))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync();
    }

    public static bool IsDailyMode(string mode) =>
        mode is "daily" or "daily-league" or "daily-short" or "fixed-auto" or "fixed-1" or "fixed-2" or
            "ai-fixed-1" or "ai-fixed-2" ||
        CopilotModelTicketModes.Contains(mode);

    public static SimulatedTicket CreateDaily(
        DateOnly date, IEnumerable<DailyTicketPick> picks, DateTime createdAtUtc, bool leagueOnly,
        string? mode = null) =>
        Create(date, false, picks.Select((p, i) => new SimulatedTicketSelection
        {
            Position = i + 1, MatchId = p.MatchId, Fixture = p.Fixture, League = p.League,
            KickoffUtc = p.KickoffUtc, Market = p.Candidate.Market, Pick = p.Candidate.Pick,
            CalibrationKey = $"DAILY|{p.Candidate.Market}|{p.Candidate.Pick}",
            Odds = Convert.ToDecimal(p.Odds), BaseOdds = Convert.ToDecimal(p.BaseOdds),
            Evidence = p.Evidence
        }), createdAtUtc, mode ?? (leagueOnly ? "daily-league" : "daily"));

    public static SimulatedTicket CreateFixed(
        DateOnly date, IEnumerable<DailyTicketPick> picks, DateTime createdAtUtc, int count, bool ai = false) =>
        Create(date, false, picks.Select((p, i) => new SimulatedTicketSelection
        {
            Position = i + 1, MatchId = p.MatchId, Fixture = p.Fixture, League = p.League,
            KickoffUtc = p.KickoffUtc, Market = "1X2", Pick = p.Candidate.Pick,
            CalibrationKey = "DAILY|1X2|" + p.Candidate.Pick,
            Odds = Convert.ToDecimal(p.Odds), BaseOdds = Convert.ToDecimal(p.BaseOdds),
            Evidence = p.Evidence
        }), createdAtUtc, ai ? $"ai-fixed-{count}" : $"fixed-{count}");

    public static SimulatedTicket CreateFixedAuto(
        DateOnly date, IEnumerable<DailyTicketPick> picks, DateTime createdAtUtc) =>
        Create(date, false, picks.Select((p, i) => new SimulatedTicketSelection
        {
            Position = i + 1, MatchId = p.MatchId, Fixture = p.Fixture, League = p.League,
            KickoffUtc = p.KickoffUtc, Market = "1X2", Pick = p.Candidate.Pick,
            CalibrationKey = "DAILY|1X2|" + p.Candidate.Pick,
            Odds = Convert.ToDecimal(p.Odds), BaseOdds = Convert.ToDecimal(p.BaseOdds),
            Evidence = p.Evidence
        }), createdAtUtc, "fixed-auto");

    public static SimulatedTicket Create(
        DateOnly date, bool safe, IEnumerable<SimulatedTicketSelection> selections, DateTime createdAtUtc,
        string? mode = null)
    {
        var ticket = new SimulatedTicket
        {
            MatchDate = date,
            CreatedAtUtc = createdAtUtc,
            Mode = mode ?? (safe ? "safe" : "value"),
            Stake = 1m,
            Selections = selections.OrderBy(x => x.Position).ToList()
        };
        Validate(ticket);
        var identity = new
        {
            date,
            ticket.Mode,
            ticket.Stake,
            Selections = ticket.Selections.OrderBy(x => x.MatchId).Select(x => new
            {
                x.MatchId, x.Market, x.Pick, x.Odds, x.KickoffUtc
            })
        };
        ticket.Fingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(identity))));
        return ticket;
    }

    public static void Validate(SimulatedTicket ticket)
    {
        bool validMode = ticket.Mode is "safe" or "value" or "1-3p3+" or "1-3p3+-safe" or "ml" or "ml-safe" or
            "ml-league" or "ml-league-safe" or "daily-league-safe" or "daily" or "daily-league" or "daily-short" or
            "fixed-auto" or "fixed-1" or "fixed-2" or "ai-fixed-1" or "ai-fixed-2" or "ft-combos" ||
            CopilotModelTicketModes.Contains(ticket.Mode);
        if (ticket.Stake <= 0 || ticket.Selections.Count == 0 ||
            !validMode ||
            ticket.CreatedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("A simulation needs a positive stake, selections, a valid mode and a UTC timestamp.");
        if (ticket.Selections.Select(x => x.MatchId).Distinct().Count() != ticket.Selections.Count)
            throw new ArgumentException("A simulated ticket cannot contain the same match twice.");
        foreach (var pick in ticket.Selections)
        {
            if (ticket.Mode == "ft-combos" && !TicketQualityPolicy.IsWinnerGoals(
                    new(pick.Market, pick.Pick, pick.CalibrationKey, "")))
                throw new ArgumentException("The ft-combos mode accepts only winner & full-time goal combinations.");
            if (pick.MatchId <= 0 || pick.Odds <= 1 || pick.BaseOdds <= 1 ||
                pick.KickoffUtc.Kind != DateTimeKind.Utc || pick.KickoffUtc <= ticket.CreatedAtUtc ||
                string.IsNullOrWhiteSpace(pick.Fixture) || string.IsNullOrWhiteSpace(pick.Market) ||
                string.IsNullOrWhiteSpace(pick.Pick) || string.IsNullOrWhiteSpace(pick.CalibrationKey) ||
                !double.IsFinite(pick.Accuracy) || pick.Accuracy is < 0 or > 1 ||
                !double.IsFinite(pick.Safe) || pick.Safe < 0 || pick.Safe > pick.Accuracy ||
                (IsDailyMode(ticket.Mode)
                    ? pick.Sample != 0 || pick.Accuracy != 0 || pick.Safe != 0
                    : pick.Sample <= 0) ||
                pick.Position < 1)
                throw new ArgumentException("Invalid simulated selection or kickoff is no longer in the future.");
        }
        if (!ticket.Selections.Select(x => x.Position).Order().SequenceEqual(
                Enumerable.Range(1, ticket.Selections.Count)))
            throw new ArgumentException("Simulated selection positions must be consecutive.");
    }

    public static async Task<(SimulatedTicket Ticket, bool Created)> SaveAsync(
        FootballDbContext db, SimulatedTicket ticket)
    {
        Validate(ticket);
        var existing = await db.SimulatedTickets.AsNoTracking().Include(x => x.Selections)
            .SingleOrDefaultAsync(x => x.Fingerprint == ticket.Fingerprint);
        if (existing != null)
            return (existing, false);

        db.SimulatedTickets.Add(ticket);
        try
        {
            await db.SaveChangesAsync();
            return (ticket, true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "IX_simulated_tickets_Fingerprint"
        })
        {
            // Concurrent identical runs must reference the one frozen simulation.
            db.ChangeTracker.Clear();
            return (await db.SimulatedTickets.AsNoTracking().Include(x => x.Selections)
                .SingleAsync(x => x.Fingerprint == ticket.Fingerprint), false);
        }
    }
}
