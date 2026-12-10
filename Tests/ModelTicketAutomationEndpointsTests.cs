using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Prediction.Services;
using Prediction.Web;
using Xunit;

namespace Prediction.Tests;

public sealed class ModelTicketAutomationEndpointsTests
{
    [Fact]
    public async Task ManualDispatchRequiresAntiforgeryAndValidDate()
    {
        var client = new FakeWorkflowClient();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IGitHubModelTicketWorkflowClient>(client);
        await using var app = builder.Build();
        app.MapGet("/test-token", (HttpContext context, IAntiforgery antiforgery) =>
            antiforgery.GetAndStoreTokens(context).RequestToken);
        app.MapModelTicketAutomation();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseCookies = true })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        try
        {
            var missingToken = await http.PostAsync("/automation/model-tickets", Form("", "2030-01-10"));
            Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
            Assert.Equal(0, client.Dispatches);

            string token = await http.GetStringAsync("/test-token");
            var invalidDate = await http.PostAsync("/automation/model-tickets", Form(token, "yesterday"));
            Assert.Equal(HttpStatusCode.BadRequest, invalidDate.StatusCode);
            Assert.Equal(0, client.Dispatches);

            var accepted = await http.PostAsync("/automation/model-tickets", Form(token, "2030-01-10"));
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            Assert.Equal(new DateOnly(2030, 1, 10), client.DispatchedDate);

            client.Configured = false;
            var unconfigured = await http.PostAsync("/automation/model-tickets", Form(token, "2030-01-10"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfigured.StatusCode);
            Assert.Equal(1, client.Dispatches);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static FormUrlEncodedContent Form(string token, string date) => new(
        new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["date"] = date
        });

    private sealed class FakeWorkflowClient : IGitHubModelTicketWorkflowClient
    {
        public bool Configured { get; set; } = true;
        public int Dispatches { get; private set; }
        public DateOnly? DispatchedDate { get; private set; }

        public Task DispatchAsync(DateOnly date, CancellationToken cancellationToken)
        {
            Dispatches++;
            DispatchedDate = date;
            return Task.CompletedTask;
        }
    }
}
