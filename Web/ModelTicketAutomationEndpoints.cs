using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Prediction.Services;

namespace Prediction.Web;

public static class ModelTicketAutomationEndpoints
{
    public static void MapModelTicketAutomation(this WebApplication app)
    {
        app.MapPost("/automation/model-tickets", async Task<IResult> (
            HttpContext context, IAntiforgery antiforgery,
            IGitHubModelTicketWorkflowClient client, CancellationToken ct) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                app.Logger.LogWarning("Rejected manual model-ticket request with invalid antiforgery token.");
                return TypedResults.Problem(statusCode: 400, title: "Invalid request",
                    detail: "Reload the dashboard and try again.");
            }

            var form = await context.Request.ReadFormAsync(ct);
            if (!DateOnly.TryParseExact(form["date"], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return TypedResults.Problem(statusCode: 400, title: "Invalid date",
                    detail: "Choose a match date in yyyy-MM-dd format.");
            if (!client.Configured)
                return TypedResults.Problem(statusCode: 503, title: "GitHub integration is not configured",
                    detail: "Set GitHub__Token on the Render web service.");

            try
            {
                await client.DispatchAsync(date, ct);
                return TypedResults.Accepted(
                    "https://github.com/dimecako/Prediction/actions/workflows/model-tickets.yml");
            }
            catch (HttpRequestException ex)
            {
                app.Logger.LogWarning(ex, "Unable to dispatch the GitHub model-ticket workflow.");
                return TypedResults.Problem(statusCode: 502, title: "GitHub dispatch failed",
                    detail: ex.StatusCode == null
                        ? "GitHub could not be reached. Wait briefly and try again."
                        : $"GitHub rejected the workflow dispatch with HTTP {(int)ex.StatusCode.Value}. " +
                          "Check the GitHub token Actions permission and GitHub Actions history.");
            }
        }).WithSummary("Manually dispatch the experimental Copilot model-ticket workflow");
    }
}
