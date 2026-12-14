using System.Net;
using System.Net.Http.Json;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class UserTimeOffsetTests(BackendFixtures sql, ITestOutputHelper output)
{
    private const string Path = "/test/user-time-offset";

    [Fact]
    public async Task Reads_the_offset_per_request_and_falls_back_to_Utc_for_invalid_values()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase(), useTestServer: false);
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };

        foreach ((string? header, int expected) in new (string?, int)[]
        {
            ("-6", -6), ("+2", 2), (null, 0), ("abc", 0), ("-6.5", 0), ("5:30", 0), ("", 0),
            ("-12", -12), ("14", 14), ("-13", 0), ("15", 0), ("-6, 2", 0)
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Path);
            if (header is not null)
                request.Headers.Add("x-offset", header);

            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var hours = await response.Content.ReadFromJsonAsync<int>();
            Assert.Equal(expected, hours);
            output.WriteLine($"GET {Path} x-offset={header ?? "(missing)"} -> {(int)response.StatusCode} {hours}");
        }
    }

    [Fact]
    public async Task Cors_allows_the_offset_header_from_either_local_app()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase(), useTestServer: false);
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };

        foreach (var origin in new[] { "http://localhost:5173", "http://localhost:5174" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, Path);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "GET");
            request.Headers.Add("Access-Control-Request-Headers", "x-offset");

            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Equal("x-offset", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Headers")));
            output.WriteLine($"OPTIONS {Path} Origin={origin} -> {(int)response.StatusCode} x-offset allowed");
        }
    }
}
