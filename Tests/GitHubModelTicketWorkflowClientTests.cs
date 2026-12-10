using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Prediction.Services;
using Xunit;

namespace Prediction.Tests;

public sealed class GitHubModelTicketWorkflowClientTests
{
    [Fact]
    public async Task DispatchTargetsMainWorkflowWithSelectedDateAndBearerToken()
    {
        var handler = new CapturingHandler(HttpStatusCode.NoContent);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GitHub:Token"] = "test-token" })
            .Build();
        var client = new GitHubModelTicketWorkflowClient(http, configuration,
            NullLogger<GitHubModelTicketWorkflowClient>.Instance);

        await client.DispatchAsync(new(2030, 1, 10), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/repos/dimecako/Prediction/actions/workflows/model-tickets.yml/dispatches",
            handler.Path);
        Assert.Equal("Bearer", handler.Authorization?.Scheme);
        Assert.Equal("test-token", handler.Authorization?.Parameter);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("main", body.RootElement.GetProperty("ref").GetString());
        Assert.Equal("2030-01-10",
            body.RootElement.GetProperty("inputs").GetProperty("target_date").GetString());
    }

    [Fact]
    public async Task DispatchSurfacesGitHubPermissionFailures()
    {
        var handler = new CapturingHandler(HttpStatusCode.Forbidden);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GitHub:Token"] = "test-token" })
            .Build();
        var client = new GitHubModelTicketWorkflowClient(http, configuration,
            NullLogger<GitHubModelTicketWorkflowClient>.Instance);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DispatchAsync(new(2030, 1, 10), CancellationToken.None));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
    }

    private sealed class CapturingHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public AuthenticationHeaderValue? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri?.PathAndQuery;
            Authorization = request.Headers.Authorization;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode);
        }
    }
}
