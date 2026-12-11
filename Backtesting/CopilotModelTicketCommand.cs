using System.Globalization;
using Prediction.Data;
using Prediction.Infrastructure;
using Prediction.Services;

public partial class Program
{
    private static async Task RunCopilotModelTicketsAsync(string[] args)
    {
        if (args.Length != 2 || !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            Console.Error.WriteLine("[COPILOT] Use: copilot-model-tickets yyyy-MM-dd.");
            CommandExecution.Fail();
            return;
        }

        string? token = Environment.GetEnvironmentVariable("COPILOT_GITHUB_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
            token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine("[COPILOT] Set COPILOT_GITHUB_TOKEN or GITHUB_TOKEN to a GitHub token with Copilot request access.");
            CommandExecution.Fail();
            return;
        }
        await using var db = new FootballDbContextFactory().CreateDbContext([]);
        await CopilotModelTicketRunner.RunAsync(db, date, token, CancellationToken.None, Console.WriteLine);
    }
}
