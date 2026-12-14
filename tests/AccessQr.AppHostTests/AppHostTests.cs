using System.Net;
using System.Net.Http.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Xunit;

namespace AccessQr.AppHostTests;

public sealed class AppHostTests
{
    [Fact]
    public async Task Starts_local_dependencies_and_serves_healthy_api()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AccessQr_AppHost>(token);

        await using var app = await builder.BuildAsync(token);
        await app.StartAsync(token);
        await Task.WhenAll(new[] { "sql", "storage", "mailpit", "keycloak", "api" }
            .Select(name => app.ResourceNotifications.WaitForResourceHealthyAsync(name, token)));
        Assert.Equal("https", app.GetEndpoint("hikcentral-mock", "https").Scheme);

        using var client = app.CreateHttpClient("api", "http");
        using var response = await client.GetAsync("/health", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", (await response.Content.ReadFromJsonAsync<HealthResponse>(token))?.Status);
    }

    private sealed record HealthResponse(string Status);
}
