using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Prediction.Services;

public interface IGitHubModelTicketWorkflowClient
{
    bool Configured { get; }
    Task DispatchAsync(DateOnly date, CancellationToken cancellationToken);
}

public sealed class GitHubModelTicketWorkflowClient(
    HttpClient httpClient, IConfiguration configuration, ILogger<GitHubModelTicketWorkflowClient> logger)
    : IGitHubModelTicketWorkflowClient
{
    private const string Repository = "dimecako/Prediction";
    private string? Token => configuration["GitHub:Token"];

    public bool Configured => !string.IsNullOrWhiteSpace(Token);

    public async Task DispatchAsync(DateOnly date, CancellationToken cancellationToken)
    {
        string? token = Token;
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("GitHub__Token is not configured on the web service.");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"repos/{Repository}/actions/workflows/model-tickets.yml/dispatches");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Content = JsonContent.Create(new
        {
            @ref = "main",
            inputs = new { target_date = date.ToString("yyyy-MM-dd") }
        });

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
            return;

        logger.LogError("GitHub model-ticket workflow dispatch failed with HTTP {StatusCode}.",
            (int)response.StatusCode);
        response.EnsureSuccessStatusCode();
    }
}
