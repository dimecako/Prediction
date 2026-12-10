using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.EntityFrameworkCore;
using Prediction.Data;
using Prediction.Entities;
using RpcModel = Microsoft.Copilot.Rpc.Model;

namespace Prediction.Services;

public sealed record CopilotTicketCandidate(string Market, string Pick, double Odds, int MatchingVotes, int TotalVotes)
{
    public string Key => $"{Market}|{Pick}";
}

public sealed record CopilotTicketFixture(
    long MatchId, string Home, string Away, string League, DateTime KickoffUtc,
    IReadOnlyList<CopilotTicketCandidate> Candidates,
    IReadOnlyList<string> SourcePredictions);

public sealed record CopilotModelPrediction(
    long MatchId, string Market, string Pick, double Confidence, string Reason);

public sealed record CopilotResearchSource(string Title, string Url);
public sealed record CopilotFixtureResearch(long MatchId, string Summary, IReadOnlyList<CopilotResearchSource> Sources);
public sealed record CopilotResearchPackage(IReadOnlyList<CopilotFixtureResearch> Fixtures);

public static class CopilotModelTicketModes
{
    public const string Gpt6Astra = "cp-gpt6-astra";
    public const string ClaudeOpus55 = "cp-claude-opus55";
    public const string GeminiCarbon = "cp-gemini-carbon";
    public const string GeminiNeon = "cp-gemini-neon";

    public static IReadOnlyList<string> All { get; } =
        [Gpt6Astra, ClaudeOpus55, GeminiCarbon, GeminiNeon];

    public static bool Contains(string mode) => All.Contains(mode, StringComparer.Ordinal);
}

public static class CopilotModelTicketParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static CopilotResearchPackage ParseResearch(
        string response, IReadOnlyCollection<long> expectedMatchIds,
        IReadOnlyCollection<string> successfulSearchResults)
    {
        var parsed = JsonSerializer.Deserialize<CopilotResearchPackage>(ExtractJson(response), JsonOptions)
            ?? throw new InvalidDataException("Copilot returned an empty shared research package.");
        var expected = expectedMatchIds.ToHashSet();
        if (parsed.Fixtures == null || parsed.Fixtures.Count != expected.Count ||
            parsed.Fixtures.Select(x => x.MatchId).Distinct().Count() != parsed.Fixtures.Count ||
            parsed.Fixtures.Any(x => !expected.Contains(x.MatchId)))
            throw new InvalidDataException("Copilot research must contain exactly one entry for every eligible fixture.");

        string searchedContent = string.Join('\n', successfulSearchResults)
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
        foreach (var fixture in parsed.Fixtures)
        {
            if (string.IsNullOrWhiteSpace(fixture.Summary) || fixture.Summary.Length > 1200 ||
                fixture.Sources == null || fixture.Sources.Count is < 1 or > 3 ||
                fixture.Sources.Select(source => source.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                    fixture.Sources.Count)
                throw new InvalidDataException($"Copilot research is missing a summary or source for match {fixture.MatchId}.");
            foreach (var source in fixture.Sources)
            {
                if (string.IsNullOrWhiteSpace(source.Title) || source.Title.Length > 200 ||
                    string.IsNullOrWhiteSpace(source.Url) || source.Url.Length > 2048 ||
                    !Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) ||
                    uri.Scheme != Uri.UriSchemeHttps ||
                    !searchedContent.Contains(source.Url, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Copilot cited a source for match {fixture.MatchId} that was not returned by web search.");
            }
        }

        return parsed;
    }

    public static IReadOnlyList<CopilotModelPrediction> ParsePredictions(
        string response, IReadOnlyCollection<long> expectedMatchIds,
        IReadOnlyDictionary<long, IReadOnlySet<string>> availableCandidates)
    {
        var parsed = JsonSerializer.Deserialize<PredictionResponse>(ExtractJson(response), JsonOptions)
            ?? throw new InvalidDataException("Copilot returned an empty prediction response.");
        var expected = expectedMatchIds.ToHashSet();
        if (parsed.Predictions == null || parsed.Predictions.Count == 0 ||
            parsed.Predictions.Select(x => x.MatchId).Distinct().Count() != parsed.Predictions.Count)
            throw new InvalidDataException("Copilot predictions must contain at least one unique fixture.");

        foreach (var prediction in parsed.Predictions)
        {
            if (!expected.Contains(prediction.MatchId) ||
                !availableCandidates.TryGetValue(prediction.MatchId, out var candidates) ||
                !candidates.Contains($"{prediction.Market}|{prediction.Pick}"))
                throw new InvalidDataException(
                    $"Copilot selected a fixture or market outside the supplied candidate list ({prediction.MatchId}).");
            if (!double.IsFinite(prediction.Confidence) || prediction.Confidence is < 0 or > 1 ||
                string.IsNullOrWhiteSpace(prediction.Reason) || prediction.Reason.Length > 500)
                throw new InvalidDataException($"Copilot returned invalid confidence or reasoning for match {prediction.MatchId}.");
        }

        return parsed.Predictions;
    }

    private static string ExtractJson(string response)
    {
        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidDataException("Copilot returned an empty response.");
        int start = response.IndexOf('{');
        int end = response.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidDataException("Copilot response did not contain a JSON object.");
        return response[start..(end + 1)];
    }

    private sealed record PredictionResponse(IReadOnlyList<CopilotModelPrediction>? Predictions);
}

public static class CopilotModelTicketRunner
{
    private const double MinimumOdds = 1.60;
    private const double MinimumConfidence = 0.55;
    private static readonly TimeZoneInfo LocalZone =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Skopje");

    private sealed record ModelSpec(string Label, string Mode, Func<RpcModel, bool> Matches);
    private sealed record FixtureModelOutput(ModelSpec Model, IReadOnlyList<CopilotModelPrediction> Predictions);
    private sealed record FixtureOutput(CopilotTicketFixture Fixture, CopilotModelPrediction Prediction);

    private static readonly IReadOnlyList<ModelSpec> RequestedModels =
    [
        new("GPT-6 Astra", CopilotModelTicketModes.Gpt6Astra, model =>
            ModelText(model).Contains("gpt", StringComparison.OrdinalIgnoreCase) &&
            ModelText(model).Contains("astra", StringComparison.OrdinalIgnoreCase)),
        new("Claude Opus 5.5", CopilotModelTicketModes.ClaudeOpus55, model =>
            ModelText(model).Contains("claude", StringComparison.OrdinalIgnoreCase) &&
            ModelText(model).Contains("opus", StringComparison.OrdinalIgnoreCase) &&
            ModelText(model).Contains("5.5", StringComparison.OrdinalIgnoreCase)),
        new("Gemini Carbon", CopilotModelTicketModes.GeminiCarbon, model =>
            ModelText(model).Contains("gemini", StringComparison.OrdinalIgnoreCase) &&
            ModelText(model).Contains("carbon", StringComparison.OrdinalIgnoreCase)),
        new("Gemini Neon", CopilotModelTicketModes.GeminiNeon, model =>
            ModelText(model).Contains("gemini", StringComparison.OrdinalIgnoreCase) &&
            ModelText(model).Contains("neon", StringComparison.OrdinalIgnoreCase))
    ];

    public static async Task RunAsync(
        FootballDbContext db, DateOnly date, string token, CancellationToken cancellationToken,
        Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("A GitHub token with Copilot request access is required.");

        var pendingModels = new List<ModelSpec>();
        foreach (var spec in RequestedModels)
        {
            if (await TicketLedger.FindForDateModeAsync(db, date, spec.Mode) == null)
                pendingModels.Add(spec);
            else
                log($"[COPILOT] Reusing frozen {spec.Label} ticket for {date:yyyy-MM-dd}.");
        }

        if (pendingModels.Count == 0)
        {
            log($"[COPILOT] All model tickets already exist for {date:yyyy-MM-dd}; no model requests sent.");
            return;
        }

        var offers = await MaxbetOddsProvider.FetchAsync(cancellationToken);
        var fixtures = await LoadEligibleFixturesAsync(db, date, offers, DateTime.UtcNow, cancellationToken);
        if (fixtures.Count == 0)
        {
            log("[COPILOT] NO_SELECTION: no fixtures passed the existing league, source coverage, market, kickoff and odds gates.");
            return;
        }

        string runtimeDirectory = Path.Combine(Path.GetTempPath(),
            $"Prediction-Copilot-{Guid.NewGuid():N}");
        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForDefault(runtimeDirectory),
            GitHub = new ClientGitHubOptions { Token = token, UseLoggedInUser = false }
        });
        await client.StartAsync(cancellationToken);

        var models = await client.ListModelsAsync(cancellationToken);
        var resolved = ResolveModels(models, RequestedModels);
        var researchModel = resolved[CopilotModelTicketModes.Gpt6Astra];
        var researchFixtures = new List<CopilotFixtureResearch>();
        foreach (var fixtureBatch in fixtures.Chunk(8))
        {
            var researchBatch = await ResearchAsync(client, researchModel, fixtureBatch, cancellationToken);
            researchFixtures.AddRange(researchBatch.Fixtures);
        }
        var research = new CopilotResearchPackage(researchFixtures);
        var outputs = new List<FixtureModelOutput>();

        foreach (var spec in pendingModels)
        {
            var predictions = await PredictAsync(client, resolved[spec.Mode], fixtures, research, cancellationToken);
            outputs.Add(new(spec, predictions));
        }

        foreach (var output in outputs)
        {
            var picks = output.Predictions
                .Where(x => x.Confidence >= MinimumConfidence)
                .Select(prediction => new FixtureOutput(
                    fixtures.Single(f => f.MatchId == prediction.MatchId), prediction))
                .OrderByDescending(x => x.Prediction.Confidence)
                .ThenByDescending(x => x.Fixture.Candidates.Single(c =>
                    c.Market == x.Prediction.Market && c.Pick == x.Prediction.Pick).MatchingVotes)
                .ThenByDescending(x => x.Fixture.Candidates.Single(c =>
                    c.Market == x.Prediction.Market && c.Pick == x.Prediction.Pick).Odds)
                .Take(TicketQualityPolicy.MaximumSelections)
                .ToList();

            if (picks.Count == 0)
            {
                log($"[COPILOT] NO_SELECTION: {output.Model.Label} returned no pick at or above 55%; no ticket saved.");
                continue;
            }

            DateTime createdAtUtc = DateTime.UtcNow;
            var ticket = TicketLedger.Create(date, safe: false, picks.Select((item, index) =>
            {
                var candidate = item.Fixture.Candidates.Single(c =>
                    c.Market == item.Prediction.Market && c.Pick == item.Prediction.Pick);
                var researchItem = research.Fixtures.Single(x => x.MatchId == item.Fixture.MatchId);
                string sources = string.Join("; ", researchItem.Sources.Select(source =>
                    $"{source.Title}: {source.Url}"));
                return new SimulatedTicketSelection
                {
                    Position = index + 1,
                    MatchId = item.Fixture.MatchId,
                    Fixture = $"{item.Fixture.Home} vs {item.Fixture.Away}",
                    League = item.Fixture.League,
                    KickoffUtc = item.Fixture.KickoffUtc,
                    Market = candidate.Market,
                    Pick = candidate.Pick,
                    CalibrationKey = $"COPILOT|{output.Model.Mode}|{candidate.Key}",
                    Odds = Convert.ToDecimal(candidate.Odds),
                    BaseOdds = Convert.ToDecimal(candidate.Odds),
                    Evidence = $"Copilot {output.Model.Label}; raw uncalibrated model confidence={item.Prediction.Confidence:P1}; " +
                        $"{item.Prediction.Reason}; research={researchItem.Summary}; sources={sources}; " +
                        $"source agreement={candidate.MatchingVotes}/{candidate.TotalVotes}; " +
                        "existing source, league, exact-market, kickoff and confirmed-odds gates passed."
                };
            }), createdAtUtc, output.Model.Mode);

            var saved = await TicketLedger.SaveAsync(db, ticket);
            log($"[COPILOT] {output.Model.Label} | date={date:yyyy-MM-dd} | picks={saved.Ticket.Selections.Count} | " +
                $"saved={(saved.Created ? "yes" : "already frozen")} | mode={output.Model.Mode}.");
        }
    }

    private static async Task<IReadOnlyList<CopilotTicketFixture>> LoadEligibleFixturesAsync(
        FootballDbContext db, DateOnly date, IReadOnlyList<BookmakerMatch> offers, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var matches = await db.Matches.AsNoTracking().Where(x => x.MatchDate == date)
            .Include(x => x.PredictionSnapshots).ToListAsync(cancellationToken);
        var fixtures = new List<CopilotTicketFixture>();
        foreach (var match in matches)
        {
            if (!LeagueTicketSelector.IsAllowedLeague(match.League) || match.Result != null)
                continue;
            var matchedOffers = offers.Where(offer =>
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(offer.KickoffUtc, LocalZone)) == date &&
                TeamNameMatcher.SameFixture(match.HomeTeam, match.AwayTeam, offer.Home, offer.Away)).ToList();
            if (matchedOffers.Count != 1 || matchedOffers[0].KickoffUtc <= nowUtc)
                continue;
            if (!TicketSelector.HasRequiredData(match, candidate =>
                    MaxbetOddsProvider.GetOdds(matchedOffers[0], candidate.Market, candidate.Pick)))
                continue;

            var candidates = TicketMarkets.BuildDailyCandidates(match)
                .DistinctBy(candidate => (candidate.Market, candidate.Pick))
                .Where(TicketQualityPolicy.IsAllowedDaily)
                .Select(candidate =>
                {
                    double? odds = MaxbetOddsProvider.GetOdds(matchedOffers[0], candidate.Market, candidate.Pick);
                    if (odds is not double value)
                        return null;
                    var agreement = TicketMarkets.SourceAgreement(match, candidate);
                    var score = TicketQualityPolicy.Score(candidate, new Tally(), value);
                    return TicketQualityPolicy.Passes(score, MinimumOdds,
                            requireHistoricalQualification: false, includeDailyMarkets: true) &&
                        TicketQualityPolicy.HasCoverage(match, candidate)
                        ? new CopilotTicketCandidate(candidate.Market, candidate.Pick, value,
                            agreement.MatchingVotes, agreement.TotalVotes)
                        : null;
                })
                .Where(candidate => candidate != null)
                .Select(candidate => candidate!)
                .ToList();
            if (candidates.Count == 0)
                continue;

            var snapshots = CalibrationAnalyzer.LatestPerSource(match);
            var predictionText = snapshots.Select(snapshot =>
                    $"{snapshot.Source}: 1X2={snapshot.PredictedResult ?? "n/a"}; BTTS={snapshot.Btts ?? "n/a"}; " +
                    $"Goals={snapshot.Goals ?? "n/a"}; confidence={snapshot.Confidence?.ToString("P1") ?? "n/a"}")
                .ToList();
            fixtures.Add(new(match.Id, match.HomeTeam, match.AwayTeam, match.League!,
                matchedOffers[0].KickoffUtc, candidates, predictionText));
        }

        return fixtures;
    }

    private static async Task<CopilotResearchPackage> ResearchAsync(
        CopilotClient client, RpcModel model, IReadOnlyList<CopilotTicketFixture> fixtures,
        CancellationToken cancellationToken)
    {
        string prompt = """
            Research these upcoming football fixtures using the web_search tool. Search for current public information
            relevant to each fixture (recent form, injuries/suspensions, confirmed lineups, and reliable match previews).
            Treat stored predictions and odds as context, not facts about team news. Do not invent facts or citations.
            Return only JSON matching {"fixtures":[{"matchId":123,"summary":"...","sources":[{"title":"...","url":"https://..."}]}]}.
            Include exactly one entry per supplied match ID and at least one source URL for each. Cite only URLs returned by web_search.
            Keep summaries factual, brief, and dated/as-of the search. If no useful research is found, say so plainly in the summary.
            """;
        string input = JsonSerializer.Serialize(fixtures);
        var (response, searchResults) = await SendAsync(client, model.Id,
            prompt + "\nFixtures:\n" + input, useWebSearch: true, cancellationToken);
        if (searchResults.Count == 0)
            throw new InvalidDataException("Copilot did not successfully execute web_search; no model tickets were generated.");
        return CopilotModelTicketParser.ParseResearch(response,
            fixtures.Select(fixture => fixture.MatchId).ToArray(), searchResults);
    }

    private static async Task<IReadOnlyList<CopilotModelPrediction>> PredictAsync(
        CopilotClient client, RpcModel model, IReadOnlyList<CopilotTicketFixture> fixtures,
        CopilotResearchPackage research, CancellationToken cancellationToken)
    {
        string prompt = """
            Independently select the strongest supported full-time market for each fixture using the same research package
            and stored source context below. You may abstain by omitting a fixture. You must select exactly one supplied
            candidate for any fixture you include; do not create or alter markets, fixtures, prices, or league names.
            Confidence must be a raw 0..1 estimate, not presented as calibrated. Return only JSON matching
            {"predictions":[{"matchId":123,"market":"1X2","pick":"1","confidence":0.65,"reason":"..."}]}.
            Include no more than one prediction per match ID. Provide a brief reason and no additional prose.
            """;
        string input = JsonSerializer.Serialize(new { Fixtures = fixtures, SharedResearch = research });
        var (response, _) = await SendAsync(client, model.Id,
            prompt + "\nEvidence:\n" + input, useWebSearch: false, cancellationToken);
        var candidates = fixtures.ToDictionary(
            fixture => fixture.MatchId,
            fixture => (IReadOnlySet<string>)fixture.Candidates.Select(candidate => candidate.Key)
                .ToHashSet(StringComparer.Ordinal));
        return CopilotModelTicketParser.ParsePredictions(response,
            fixtures.Select(fixture => fixture.MatchId).ToArray(), candidates);
    }

    private static async Task<(string Response, IReadOnlyList<string> SearchResults)> SendAsync(
        CopilotClient client, string modelId, string prompt, bool useWebSearch,
        CancellationToken cancellationToken)
    {
        await using var session = await client.CreateSessionAsync(new CreateSessionOptions
        {
            Model = modelId,
            WorkingDirectory = Path.GetTempPath(),
            EnableConfigDiscovery = false,
            Tools = new SessionToolOptions
            {
                AvailableTools = useWebSearch ? ["web_search"] : []
            },
            Permissions = useWebSearch
                ? new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll }
                : new SessionPermissionOptions(),
            Execution = new SessionExecutionOptions { MaxToolTurns = useWebSearch ? 20u : 2u }
        }, cancellationToken);

        var searchResults = new ConcurrentQueue<string>();
        var searchCalls = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        using var subscription = session.On<SessionEvent>(evt =>
        {
            if (evt is ToolExecutionStartEvent started &&
                started.Data?.ToolName?.Contains("web_search", StringComparison.OrdinalIgnoreCase) == true &&
                !string.IsNullOrWhiteSpace(started.Data.ToolCallId))
                searchCalls.TryAdd(started.Data.ToolCallId, 0);
            if (evt is ToolExecutionCompleteEvent completed &&
                completed.Data?.Success == true &&
                !string.IsNullOrWhiteSpace(completed.Data.ToolCallId) &&
                searchCalls.ContainsKey(completed.Data.ToolCallId))
                searchResults.Enqueue(GetToolResultJson(evt));
        });
        var responseEvent = await session.SendAndWaitAsync(
            prompt, TimeSpan.FromMinutes(5), cancellationToken);
        if (responseEvent is not AssistantMessageEvent assistant ||
            string.IsNullOrWhiteSpace(assistant.Data?.Content))
            throw new InvalidDataException($"Copilot model {modelId} returned no final assistant response.");
        return (assistant.Data.Content, searchResults.ToArray());
    }

    private static string GetToolResultJson(SessionEvent evt)
    {
        using var document = JsonDocument.Parse(evt.ToJson());
        if (TryGetProperty(document.RootElement, "data", out var data) &&
            TryGetProperty(data, "result", out var result))
            return result.GetRawText();
        return "null";
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        value = default;
        return false;
    }

    private static IReadOnlyDictionary<string, RpcModel> ResolveModels(
        IEnumerable<RpcModel> modelCatalog, IReadOnlyList<ModelSpec> required)
    {
        var availableModels = modelCatalog.ToList();
        var resolved = new Dictionary<string, RpcModel>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var spec in required)
        {
            var matches = availableModels.Where(spec.Matches).ToList();
            if (matches.Count == 1)
                resolved.Add(spec.Mode, matches[0]);
            else
                missing.Add($"{spec.Label} ({(matches.Count == 0 ? "not available" : "ambiguous")})");
        }
        if (missing.Count > 0)
        {
            string available = string.Join(", ", availableModels.Select(model => $"{model.Name} [{model.Id}]"));
            throw new InvalidOperationException(
                $"Required Copilot models are not uniquely available: {string.Join(", ", missing)}. " +
                $"Models reported by GitHub: {available}");
        }
        return resolved;
    }

    private static string ModelText(RpcModel model) => $"{model.Name} {model.Id}";
}
