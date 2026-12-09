using System.Collections.Generic;
using Prediction.Services;

public partial class ProductionConsensusAggregator
{
    public int AttachSoccerPlatformExperiment(List<SiteMatch> predictions)
    {
        int attached = 0, ambiguous = 0;
        var matched = new Dictionary<UnifiedMatch, List<SiteMatch>>();
        foreach (var prediction in predictions)
        {
            string? league = LeagueTicketSelector.GetAllowedLeagueIdentity(prediction.League);
            if (league == null)
                continue;
            var candidates = unifiedDb.Values.Where(match =>
                LeagueTicketSelector.GetAllowedLeagueIdentity(match.League) == league &&
                TeamNameMatcher.SameFixture(prediction.HomeTeam, prediction.AwayTeam,
                    match.HomeOrig, match.AwayOrig)).ToList();
            if (candidates.Count != 1)
            {
                if (candidates.Count > 1)
                    ambiguous++;
                continue;
            }
            var match = candidates[0];
            if (!matched.TryGetValue(match, out var group))
                matched[match] = group = [];
            group.Add(prediction);
        }
        foreach (var (match, group) in matched)
        {
            if (group.Count != 1 || match.Sources.ContainsKey("SoccerPlatform"))
            {
                Console.Error.WriteLine($"[SoccerPlatform] Duplicate source fixture for {match.HomeOrig} vs {match.AwayOrig}; skipped.");
                continue;
            }
            var prediction = group[0];
            match.Sources["SoccerPlatform"] = new MatchSourceData
            {
                Tip = prediction.Tip,
                Prob = prediction.Prob,
                PredictionValidUntilUtc = prediction.PredictionValidUntilUtc
            };
            attached++;
        }
        Console.WriteLine($"[SoccerPlatform] Experiment: attached={attached}, ambiguous={ambiguous}; display only.");
        return attached;
    }

    public int AttachBetMinesExperiment(List<SiteMatch> betMinesMatches)
    {
        int attached = 0;
        foreach (var betMines in betMinesMatches)
        {
            var unified = unifiedDb.Values.FirstOrDefault(match =>
                TeamNameMatcher.SameFixture(
                    betMines.HomeTeam,
                    betMines.AwayTeam,
                    match.HomeOrig,
                    match.AwayOrig));
            if (unified == null)
                continue;

            unified.Sources["BetMines"] = new MatchSourceData
            {
                SourceMatchId = betMines.SourceMatchId,
                Tip = betMines.Tip,
                Prob = betMines.Prob,
                Score = betMines.Score,
                Btts = betMines.Btts,
                BttsMarket = betMines.BttsMarket,
                GoalsMarket = betMines.GoalsMarket
            };
            attached++;
        }

        Console.WriteLine(
            $"[BETMINES EXPERIMENT] Attached {attached}/{betMinesMatches.Count} matches " +
            "as display-only snapshots.");
        return attached;
    }

    public void ExecutePipeline(
    List<SiteMatch> forebet,
    List<SiteMatch> statarea,
    List<SiteMatch> predictz,
    List<SiteMatch> wdw,
    List<SiteMatch> zulubet,
    List<SiteMatch> vitibet,
    List<SiteMatch> feedinco,
    List<SiteMatch> soccerVista,
    List<SiteMatch> footyStats,
    List<SiteMatch> oddslot,
    List<SiteMatch> theDatabetics)
    {
        var sourceLists = new[]
        {
            forebet, statarea, predictz, wdw, zulubet, vitibet, feedinco,
            soccerVista, footyStats, oddslot, theDatabetics
        };
        var leagueAnchors = sourceLists.SelectMany(source => source)
            .Where(match => !string.IsNullOrWhiteSpace(match.League)).ToList();
        foreach (var diagnosis in LeagueTicketSelector.Diagnose(leagueAnchors.Select(match => match.League))
                     .Where(item => item.Eligibility == LeagueEligibility.Unrecognized))
            Console.WriteLine($"[LEAGUE FILTER] Unrecognized source league: {diagnosis.League} ({diagnosis.Count}).");
        int filtered = 0;
        var conflictingLeagues = new Dictionary<string, int>(StringComparer.Ordinal);
        bool TryResolveAllowedLeague(SiteMatch match, out string league)
        {
            var matches = leagueAnchors.Where(anchor =>
                TeamNameMatcher.SameFixture(match.HomeTeam, match.AwayTeam,
                    anchor.HomeTeam, anchor.AwayTeam)).ToList();
            var allowedIdentities = matches.Select(anchor =>
                    LeagueTicketSelector.GetAllowedLeagueIdentity(anchor.League))
                .Where(identity => identity != null)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (allowedIdentities.Count != 1 ||
                matches.Any(anchor => LeagueTicketSelector.GetAllowedLeagueIdentity(anchor.League) == null &&
                    !LeagueTicketSelector.IsUnqualifiedAliasOf(anchor.League, allowedIdentities[0]!)))
            {
                if (allowedIdentities.Count > 0)
                {
                    string labels = string.Join(" | ", LeagueTicketSelector.Diagnose(matches.Select(anchor => anchor.League))
                        .Select(item => item.League).OrderBy(label => label, StringComparer.Ordinal));
                    conflictingLeagues[labels] = conflictingLeagues.GetValueOrDefault(labels) + 1;
                }
                league = "";
                return false;
            }

            league = allowedIdentities[0]!;
            return true;
        }

        foreach (var sourceMatches in sourceLists)
        {
            int before = sourceMatches.Count;
            sourceMatches.RemoveAll(match =>
            {
                if (!TryResolveAllowedLeague(match, out string league))
                    return true;
                match.League = league;
                return false;
            });
            filtered += before - sourceMatches.Count;
        }
        Console.WriteLine($"[LEAGUE FILTER] Removed {filtered} source predictions without a unique " +
            "league-bearing prediction-source match in the configured league allowlist.");
        foreach (var (labels, count) in conflictingLeagues.OrderByDescending(item => item.Value))
            Console.WriteLine($"[LEAGUE FILTER] Conflicting source leagues ({count} predictions): {labels}");

        Console.WriteLine("\n--- MERGE PHASE ---");
        Console.WriteLine(
    $"Forebet: {forebet.Count} | " +
    $"PredictZ: {predictz.Count} | " +
    $"Statarea: {statarea.Count} | " +
    $"WinDrawWin: {wdw.Count} | " +
    $"ZuluBet: {zulubet.Count} | " +
    $"Vitibet: {vitibet.Count} | " +
    $"Feedinco: {feedinco.Count} | " +
    $"SoccerVista: {soccerVista.Count} | " +
    $"FootyStats: {footyStats.Count} | " +
    $"Oddslot: {oddslot.Count} | " +
    $"TheDatabetics: {theDatabetics.Count}");

        foreach (var m in forebet)   MergeMatch(m);
        foreach (var m in predictz)  MergeMatch(m);
        foreach (var m in statarea)  MergeMatch(m);
        foreach (var m in wdw)       MergeMatch(m);
        foreach (var match in zulubet) MergeMatch(match);
        foreach (var match in vitibet) MergeMatch(match);
        foreach (var match in feedinco) MergeMatch(match);
        foreach (var match in soccerVista) MergeMatch(match);
        foreach (var match in footyStats) MergeMatch(match);
        foreach (var match in oddslot) MergeMatch(match);
        foreach (var match in theDatabetics) MergeMatch(match);

        Console.WriteLine();
        Console.WriteLine("--- MERGE DIAGNOSTICS ---");

        var distribution = unifiedDb.Values
            .GroupBy(m => m.Sources.Values.Count(s => s != null))
            .OrderBy(x => x.Key);

        foreach (var group in distribution)
        {
            Console.WriteLine(
                $"{group.Key} source(s): {group.Count()} matches");
        }

        Console.WriteLine($"TOTAL unified fixtures: {unifiedDb.Count}");

        PrintPotentialMergeMisses();

        Console.WriteLine();
        Console.WriteLine("--- SINGLE SOURCE DIAGNOSTICS ---");

        var singleSourceBySite = unifiedDb.Values
            .Where(m => m.Sources.Values.Count(s => s != null) == 1)
            .Select(m => new
            {
                Match = m,
                Source = m.Sources
                    .First(x => x.Value != null)
                    .Key
            })
            .GroupBy(x => x.Source)
            .OrderByDescending(g => g.Count());

        foreach (var group in singleSourceBySite)
        {
            Console.WriteLine(
                $"{group.Key}: {group.Count()} single-source matches");
        }

        Console.WriteLine();
        Console.WriteLine("--- SINGLE SOURCE SAMPLES ---");

        foreach (var source in unifiedDb.Values
            .Where(m => m.Sources.Values.Count(s => s != null) == 1)
            .Select(m => m.Sources.First(x => x.Value != null).Key)
            .Distinct())
        {
            Console.WriteLine();
            Console.WriteLine($"[{source}]");

            var samples = unifiedDb.Values
                .Where(m =>
                    m.Sources.Values.Count(s => s != null) == 1 &&
                    m.Sources.Any(x =>
                        x.Key == source &&
                        x.Value != null))
                .Take(10);

            foreach (var match in samples)
            {
                Console.WriteLine(
                    $"  {match.HomeOrig} vs {match.AwayOrig}");
            }
        }
            
    }
}
