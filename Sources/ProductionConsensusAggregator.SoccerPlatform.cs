using System.Globalization;
using System.Net.Http;
using Newtonsoft.Json.Linq;

public partial class ProductionConsensusAggregator
{
    public async Task<List<SiteMatch>> ParseSoccerPlatformAsync()
    {
        var date = DateOnly.ParseExact(targetDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        string url = $"https://soccerplatform.me/wp-json/odds/v1/matches?date={date:yyyy-MM-dd}&tz=Europe%2FSkopje";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            string response = await client.GetStringAsync(url);
            var matches = ParseSoccerPlatformResponse(response, date, DateTimeOffset.UtcNow);
            Console.WriteLine($"[SoccerPlatform] Parsed {matches.Count} upcoming predictions.");
            return matches;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
            Newtonsoft.Json.JsonException or InvalidDataException)
        {
            Console.Error.WriteLine($"[SoccerPlatform] Collection failed: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    public static List<SiteMatch> ParseSoccerPlatformResponse(
        string response, DateOnly target, DateTimeOffset now)
    {
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(response))
        {
            DateParseHandling = Newtonsoft.Json.DateParseHandling.None
        };
        var json = JObject.Load(reader);
        if (json["matches"] is not JArray rows)
            throw new InvalidDataException("SoccerPlatform response has no matches array.");

        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Skopje");
        var matches = new List<SiteMatch>();
        int rejected = 0;
        foreach (var row in rows)
        {
            string home = row["home_team"]?.ToString().Trim() ?? "";
            string away = row["away_team"]?.ToString().Trim() ?? "";
            string country = row["country"]?.ToString().Trim() ?? "";
            string league = row["league"]?.ToString().Trim() ?? "";
            string tip = row["pick"]?.ToString().Trim().ToUpperInvariant() ?? "";
            if (home.Length == 0 || away.Length == 0 || country.Length == 0 || league.Length == 0 ||
                tip is not ("1" or "X" or "2" or "1X" or "X2" or "12") ||
                !DateTimeOffset.TryParse(row["date_time"]?.ToString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var kickoff) ||
                !HasExplicitOffset(row["date_time"]?.ToString()) ||
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(kickoff, zone).DateTime) != target)
            {
                rejected++;
                continue;
            }
            if (kickoff <= now)
                continue;

            int? probability = tip switch
            {
                "1" => ReadSoccerPlatformProbability(row["prob_home"]),
                "X" => ReadSoccerPlatformProbability(row["prob_draw"]),
                "2" => ReadSoccerPlatformProbability(row["prob_away"]),
                _ => null
            };
            matches.Add(new SiteMatch
            {
                SiteName = "SoccerPlatform",
                HomeTeam = home,
                AwayTeam = away,
                League = $"{country} {league}",
                Tip = tip,
                Prob = probability,
                PredictionValidUntilUtc = kickoff.UtcDateTime
            });
        }
        if (rejected > 0)
            Console.Error.WriteLine($"[SoccerPlatform] Rejected {rejected} rows with invalid fixture, league, pick or date.");
        return matches;
    }

    private static bool HasExplicitOffset(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
         System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d{2}:\d{2}$"));

    private static int? ReadSoccerPlatformProbability(JToken? value) =>
        int.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
        parsed is >= 0 and <= 100 ? parsed : null;
}
