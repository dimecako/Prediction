using System.ClientModel;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using System.Globalization;

namespace Prediction.Services;

public sealed class PredictionSnapshotWriter
{
    private readonly FootballDbContext db;

    public PredictionSnapshotWriter(FootballDbContext db)
    {
        this.db = db;
    }

    public static Prediction.Entities.Match? ResolveStoredMatch(
        Prediction.Entities.Match? exact,
        IReadOnlyCollection<Prediction.Entities.Match> linked,
        IReadOnlyCollection<PredictionSnapshot> snapshots,
        IEnumerable<(string Source, string SourceMatchId)> sourceLinks)
    {
        var candidates = linked.Concat(exact == null ? [] : new[] { exact })
            .DistinctBy(x => x.Id).OrderBy(x => x.Id).ToList();
        if (candidates.Count <= 1)
            return candidates.SingleOrDefault();

        if (!sourceLinks.Any(link => ResultMatchResolver.AreVerifiedDuplicates(
                candidates, snapshots, link.Source, link.SourceMatchId)))
            throw new PredictionIdentityConflictException(
                exact == null ? PredictionIdentityConflict.StoredSourceIds :
                    PredictionIdentityConflict.FixtureAndSourceIds,
                candidates.Select(x => x.Id));

        // Preserve the exact canonical fixture when present; never merge or rename stored rows.
        return exact ?? candidates[0];
    }

    private static string? CleanValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string cleaned = value.Trim();

        return cleaned == "-"
            ? null
            : cleaned;
    }

    public async Task SaveAllowedAsync(
        string targetDate,
        IReadOnlyCollection<UnifiedMatch> matches)
    {
        var allowed = new Dictionary<UnifiedMatch, string>();
        int outOfScope = 0;
        foreach (var match in matches)
        {
            if (!LeagueTicketSelector.IsAllowedLeague(match.League))
            {
                outOfScope++;
                continue;
            }
            allowed.Add(match, LeagueTicketSelector.GetAllowedLeagueIdentity(match.League)!);
        }

        Console.WriteLine($"[DB] League scope: allowed={allowed.Count}; out-of-scope={outOfScope}. " +
            "League identity came from a league-bearing prediction source.");
        var captured = allowed.Keys.ToList();
        await SuggestPotentialMergeMissesAsync(targetDate, captured);
        await SaveAsync(targetDate, captured, allowed);
    }

    public Task SaveAsync(string targetDate, IReadOnlyCollection<UnifiedMatch> matches) =>
        SaveAsync(targetDate, matches, null);

    private async Task SuggestPotentialMergeMissesAsync(
        string targetDate, IReadOnlyCollection<UnifiedMatch> captures)
    {
        string? apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey) || captures.Count == 0)
            return;
        if (!DateOnly.TryParseExact(targetDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var matchDate))
            throw new ArgumentException($"Invalid targetDate: {targetDate}", nameof(targetDate));

        var capturedFixtures = captures.Select(ToCaptureFixture).ToList();
        var exactIds = capturedFixtures.Select(x => MatchIdentity.BuildExternalMatchId(
            targetDate, x.HomeTeam, x.AwayTeam)).ToHashSet(StringComparer.Ordinal);
        var storedMatches = await db.Matches.AsNoTracking().AsSplitQuery()
            .Include(x => x.PredictionSnapshots)
            .Where(x => x.MatchDate == matchDate && !exactIds.Contains(x.ExternalMatchId))
            .ToListAsync();
        var storedFixtures = storedMatches.Select(ToStoredFixture).ToList();

        var candidates = CaptureMatchAiSuggester.FindPotentialPairs(capturedFixtures)
            .Concat(CaptureMatchAiSuggester.FindPotentialPairs(capturedFixtures, storedFixtures))
            .OrderByDescending(x => x.NameMatches)
            .ToList();
        if (candidates.Count == 0)
            return;

        int attempted = Math.Min(candidates.Count, CaptureMatchAiSuggester.MaximumSuggestions);
        Console.WriteLine($"[CAPTURE-AI] Reviewing {attempted}/{candidates.Count} possible merge candidate(s); " +
            "suggestions only, no records will be merged.");
        for (int i = 0; i < attempted; i++)
        {
            var candidate = candidates[i];
            try
            {
                var suggestion = await CaptureMatchAiSuggester.SuggestAsync(targetDate, candidate, apiKey);
                string first = $"{CleanAiText(candidate.First.HomeTeam)} vs {CleanAiText(candidate.First.AwayTeam)}";
                string second = $"{CleanAiText(candidate.Second.HomeTeam)} vs {CleanAiText(candidate.Second.AwayTeam)}";
                string verdict = suggestion.SameFixture switch
                {
                    true => "POSSIBLE SAME FIXTURE",
                    false => "LIKELY DIFFERENT FIXTURES",
                    _ => "ABSTAINED"
                };
                Console.WriteLine($"[CAPTURE-AI] {verdict} ({candidate.First.Origin} / " +
                    $"{candidate.Second.Origin}): {first} <-> {second}; " +
                    $"{CleanAiText(suggestion.Reason)} No records changed.");
            }
            catch (Exception ex) when (ex is ClientResultException or HttpRequestException or
                JsonException or InvalidDataException)
            {
                Console.WriteLine($"[CAPTURE-AI] Suggestion unavailable ({ex.GetType().Name}): " +
                    $"{CleanAiText(ex.Message)}");
            }
        }

        if (candidates.Count > attempted)
            Console.WriteLine($"[CAPTURE-AI] Limit reached; {candidates.Count - attempted} candidate(s) " +
                "were not sent to AI.");
    }

    private static CaptureMatchFixture ToCaptureFixture(UnifiedMatch match) => new(
        match.HomeOrig, match.AwayOrig, match.League,
        match.Sources.Where(x => x.Value != null && !string.IsNullOrWhiteSpace(x.Value.SourceMatchId))
            .Select(x => $"{x.Key}:{x.Value!.SourceMatchId}").Distinct().ToList(),
        "capture");

    private static CaptureMatchFixture ToStoredFixture(Match match) => new(
        match.HomeTeam, match.AwayTeam, match.League,
        match.PredictionSnapshots.Where(x => !string.IsNullOrWhiteSpace(x.SourceMatchId))
            .Select(x => $"{x.Source}:{x.SourceMatchId}").Distinct().ToList(),
        "stored");

    private static string CleanAiText(string value) => string.Concat(value.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format
            ? ' ' : c));

    private async Task SaveAsync(
    string targetDate,
    IReadOnlyCollection<UnifiedMatch> matches,
    IReadOnlyDictionary<UnifiedMatch, string>? leagueByMatch)
    {
        DateTime capturedAtUtc = DateTime.UtcNow;

        if (!DateOnly.TryParseExact(
        targetDate,
        "yyyy-MM-dd",
        CultureInfo.InvariantCulture,
        DateTimeStyles.None,
        out var matchDate))
        {
            throw new ArgumentException(
                $"Invalid targetDate: {targetDate}",
                nameof(targetDate));
        }

        DateTime kickoffUtc =
            DateTime.SpecifyKind(
                matchDate.ToDateTime(TimeOnly.MinValue),
                DateTimeKind.Utc);

        int matchesCreated = 0;
        int matchesExisting = 0;
        int snapshotsCreated = 0;
        var conflicts = new List<PredictionIdentityConflictException>();
        int captureIndex = 0;

        Console.WriteLine(
            $"[DB] Saving {matches.Count} unified matches for {targetDate}");

        foreach (var unified in matches)
        {
            captureIndex++;
            string externalMatchId =
                MatchIdentity.BuildExternalMatchId(
                    targetDate,
                    unified.HomeOrig,
                    unified.AwayOrig);

            var match =
                db.Matches.Local
                    .FirstOrDefault(
                        x => x.ExternalMatchId == externalMatchId)
                ??
                await db.Matches
                    .SingleOrDefaultAsync(
                        x => x.ExternalMatchId == externalMatchId);

            var sourceLinks = unified.Sources.Where(x => x.Value != null &&
                !string.IsNullOrWhiteSpace(x.Value.SourceMatchId)).ToList();
            var linkedMatchIds = new HashSet<long>();
            var localLinks = db.Matches.Local.Where(x => x.MatchDate == matchDate &&
                sourceLinks.Any(link => x.PredictionSnapshots.Any(s =>
                    s.Source == link.Key && s.SourceMatchId == link.Value!.SourceMatchId))).ToList();
            foreach (var link in sourceLinks)
            {
                string source = link.Key;
                string sourceId = link.Value!.SourceMatchId!;
                var linked = await db.PredictionSnapshots
                    .Where(x => x.Match.MatchDate == matchDate &&
                        x.Source == source && x.SourceMatchId == sourceId)
                    .Select(x => x.MatchId).Distinct().ToListAsync();
                linkedMatchIds.UnionWith(linked);
                linkedMatchIds.UnionWith(db.Matches.Local.Where(x => x.MatchDate == matchDate &&
                    x.Id != 0 && x.PredictionSnapshots.Any(s => s.Source == source &&
                        s.SourceMatchId == sourceId)).Select(x => x.Id));
            }
            if (localLinks.Any(x => x.Id == 0))
            {
                if (localLinks.Count != 1 || linkedMatchIds.Count > 0 ||
                    match != null && !ReferenceEquals(match, localLinks[0]))
                {
                    var conflict = new PredictionIdentityConflictException(
                        PredictionIdentityConflict.CurrentCapture, linkedMatchIds);
                    conflicts.Add(conflict);
                    Console.Error.WriteLine($"[DB] Capture row {captureIndex}: {conflict.Diagnostic}; unresolved, skipped.");
                    continue;
                }
                match = localLinks[0];
                Console.WriteLine("[DB] Reusing unsaved fixture by source ID; canonical names preserved.");
            }
            if (linkedMatchIds.Count > 0)
            {
                long exactId = match?.Id ?? 0;
                var group = await db.Matches.Include(x => x.PredictionSnapshots)
                    .Include(x => x.Result)
                    .Where(x => linkedMatchIds.Contains(x.Id) || x.Id == exactId).ToListAsync();
                var groupSnapshots = group.SelectMany(x => x.PredictionSnapshots).ToList();
                try
                {
                    match = ResolveStoredMatch(match, group, groupSnapshots,
                        sourceLinks.Select(link => (link.Key, link.Value!.SourceMatchId!)));
                }
                catch (PredictionIdentityConflictException conflict)
                {
                    conflicts.Add(conflict);
                    Console.Error.WriteLine($"[DB] Capture row {captureIndex}: {conflict.Diagnostic}; unresolved, skipped.");
                    continue;
                }
            }

            if (match == null)
            {
                match = new Prediction.Entities.Match
                {
                    ExternalMatchId = externalMatchId,
                    HomeTeam = unified.HomeOrig,
                    AwayTeam = unified.AwayOrig,
                    League = leagueByMatch?.GetValueOrDefault(unified),
                    MatchDate = matchDate,
                    KickoffUtc = kickoffUtc,
                    CreatedAtUtc = capturedAtUtc,
                    UpdatedAtUtc = capturedAtUtc
                };

                db.Matches.Add(match);

                matchesCreated++;
            }
            else
            {
                match.MatchDate = matchDate;
                if (leagueByMatch != null)
                    match.League = leagueByMatch[unified];

                if (!match.KickoffUtc.HasValue)
                    match.KickoffUtc = kickoffUtc;

                match.UpdatedAtUtc = capturedAtUtc;

                matchesExisting++;
            }

            foreach (var sourceEntry in unified.Sources)
            {
                MatchSourceData? sourceData = sourceEntry.Value;

                if (sourceData == null)
                    continue;

                string source = sourceEntry.Key;

                if (CalibrationAnalyzer.IsExperimentalSource(source) &&
                    (!sourceData.PredictionValidUntilUtc.HasValue ||
                     sourceData.PredictionValidUntilUtc.Value <= DateTime.UtcNow))
                {
                    Console.Error.WriteLine($"[DB] {source} prediction for {unified.HomeOrig} vs {unified.AwayOrig} expired before capture; skipped.");
                    continue;
                }

                string? predictedResult =
                    CleanValue(sourceData.Tip);

                string? predictedScore =
                    CleanValue(sourceData.Score);

                string? btts =
                    CleanValue(sourceData.BttsMarket);

                string? goals =
                    CleanValue(sourceData.GoalsMarket);

                double? confidence =
                    sourceData.Prob.HasValue
                        ? sourceData.Prob.Value / 100.0
                        : null;

                PredictionSnapshot? lastSnapshot = null;

                if (match.Id != 0)
                {
                    lastSnapshot = await db.PredictionSnapshots
                        .AsNoTracking()
                        .Where(x =>
                            x.MatchId == match.Id &&
                            x.Source == source)
                        .OrderByDescending(x => x.CapturedAtUtc)
                        .FirstOrDefaultAsync();
                }

                bool unchanged =
                    lastSnapshot != null &&
                    lastSnapshot.SourceMatchId == sourceData.SourceMatchId &&
                    lastSnapshot.PredictedResult == predictedResult &&
                    lastSnapshot.PredictedScore == predictedScore &&
                    lastSnapshot.Btts == btts &&
                    lastSnapshot.Goals == goals &&
                    lastSnapshot.Confidence == confidence;

                if (unchanged)
                    continue;

                match.PredictionSnapshots.Add(
                    new PredictionSnapshot
                    {
                        Source = source,
                        SourceMatchId = sourceData.SourceMatchId,
                        PredictedResult = predictedResult,
                        PredictedScore = predictedScore,
                        Btts = btts,
                        Goals = goals,
                        Confidence = confidence,
                        CapturedAtUtc = capturedAtUtc
                    });

                snapshotsCreated++;
            }
        }

        if (conflicts.Count > 0)
        {
            Console.Error.WriteLine($"[DB] Rejected {conflicts.Count} identity conflicts; no capture changes saved, capture FAILED.");
            throw conflicts[0];
        }

        int changes = await db.SaveChangesAsync();

        Console.WriteLine(
            $"[DB] Saved. New matches: {matchesCreated}, " +
            $"existing matches: {matchesExisting}, " +
            $"snapshots: {snapshotsCreated}, " +
            $"EF changes: {changes}");
    }
}
