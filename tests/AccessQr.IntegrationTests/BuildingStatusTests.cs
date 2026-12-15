using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BuildingStatusTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Admin = "sysadmin@dollarcity.com";

    [Fact]
    public async Task Deactivates_activates_and_unarchives_with_one_audit_per_transition()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var building = await SeededAsync(app, "ED-001");
        var otherId = (await SeededAsync(app, "ED-002")).Id;
        var before = await StateAsync(app, building.Id);

        var deactivated = await PatchAsync(client, $"{building.Id}/status/INACTIVE");
        Assert.Equal(new BuildingStatusResult(building.Id, "ED-001", building.Name, "INACTIVE", null), deactivated);
        Assert.False(await AcceptsAsync(app, building.Id));
        Assert.Equal(new BuildingListCounters(1, 1, 0), await CountersAsync(client));

        Assert.Equal("ACTIVE", (await PatchAsync(client, $"{building.Id}/status/ACTIVE")).Status);
        Assert.True(await AcceptsAsync(app, building.Id));

        var archivedAt = await ArchiveAsync(app, building.Id);
        Assert.Equal(new BuildingListCounters(1, 0, 1), await CountersAsync(client));
        Assert.False(await AcceptsAsync(app, building.Id));
        var unarchived = await PatchAsync(client, $"{building.Id}/unarchive");
        Assert.Equal(new BuildingStatusResult(building.Id, "ED-001", building.Name, "ACTIVE", null), unarchived);
        Assert.True(await AcceptsAsync(app, building.Id));
        Assert.Equal(new BuildingListCounters(2, 0, 0), await CountersAsync(client));

        var after = await StateAsync(app, building.Id);
        Assert.True(after.UpdatedAt > before.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, after.UpdatedAt.Offset);
        Assert.Equal((before.Code, before.Name, before.Address, before.ActiveTenantCount, before.CreatedAt),
            (after.Code, after.Name, after.Address, after.ActiveTenantCount, after.CreatedAt));
        Assert.Equal(otherId, (await SeededAsync(app, "ED-002")).Id);

        var audits = await AuditsAsync(app, building.Id);
        Assert.Equal(
            new[]
            {
                (ChangeBuildingStatus.Deactivated, """{"status":"ACTIVE","archivedAt":null}""",
                    """{"status":"INACTIVE","archivedAt":null}"""),
                (ChangeBuildingStatus.Activated, """{"status":"INACTIVE","archivedAt":null}""",
                    """{"status":"ACTIVE","archivedAt":null}"""),
                (ChangeBuildingStatus.Unarchived, $$"""{"status":"INACTIVE","archivedAt":{{JsonSerializer.Serialize(archivedAt)}}}""",
                    """{"status":"ACTIVE","archivedAt":null}"""),
            },
            audits.Select(record => (record.Action, record.BeforeJson!, record.AfterJson!)));
        var adminId = await UserIdAsync(app, Admin);
        Assert.All(audits, record =>
        {
            Assert.Equal(adminId, record.Actor);
            Assert.False(string.IsNullOrWhiteSpace(record.IpAddress));
            Assert.False(string.IsNullOrWhiteSpace(record.CorrelationId));
        });
    }

    [Fact]
    public async Task Rejects_invalid_transitions_unknown_statuses_and_unknown_buildings_without_auditing()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var building = await SeededAsync(app, "ED-001");

        await AssertErrorAsync(client, $"{building.Id}/status/ACTIVE", HttpStatusCode.BadRequest, "INVALID_TRANSITION");
        await AssertErrorAsync(client, $"{building.Id}/unarchive", HttpStatusCode.BadRequest, "INVALID_TRANSITION");
        var error = await AssertErrorAsync(client, $"{building.Id}/status/ARCHIVED", HttpStatusCode.BadRequest,
            "VALIDATION_ERROR");
        Assert.Equal("status", error.Field);
        await AssertErrorAsync(client, $"{building.Id}/status/inactive", HttpStatusCode.BadRequest, "VALIDATION_ERROR");
        await AssertErrorAsync(client, $"{Guid.CreateVersion7()}/status/INACTIVE", HttpStatusCode.NotFound,
            ChangeBuildingStatus.NotFoundCode);
        await AssertErrorAsync(client, $"{Guid.CreateVersion7()}/unarchive", HttpStatusCode.NotFound,
            ChangeBuildingStatus.NotFoundCode);

        await ArchiveAsync(app, building.Id);
        await AssertErrorAsync(client, $"{building.Id}/status/ACTIVE", HttpStatusCode.BadRequest, "INVALID_TRANSITION");
        await AssertErrorAsync(client, $"{building.Id}/status/INACTIVE", HttpStatusCode.BadRequest, "INVALID_TRANSITION");

        Assert.Empty(await AuditsAsync(app, building.Id));
        var state = await StateAsync(app, building.Id);
        Assert.Equal(BuildingStatus.Inactive, state.Status);
        Assert.NotNull(state.ArchivedAt);
    }

    [Fact]
    public async Task Forbids_callers_without_the_update_permission_and_audits_the_denial()
    {
        await using var app = await StartAsync();
        const string limitedEmail = "bo.limited@dollarcity.com";
        using var limited = await ClientAsync(app, limitedEmail);
        var building = await SeededAsync(app, "ED-001");
        const string route = "/api/v1/buildings/{id:guid}/status/{status}";

        await AssertErrorAsync(limited, $"{building.Id}/status/INACTIVE", HttpStatusCode.Forbidden, "FORBIDDEN");
        await AssertErrorAsync(limited, $"{building.Id}/unarchive", HttpStatusCode.Forbidden, "FORBIDDEN");

        Assert.Equal(BuildingStatus.Active, (await StateAsync(app, building.Id)).Status);
        Assert.Empty(await AuditsAsync(app, building.Id));
        var limitedId = await UserIdAsync(app, limitedEmail);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limitedId
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(route)));
    }

    [Fact]
    public async Task Reports_unknown_buildings_as_not_accepting_visit_requests()
    {
        await using var app = await StartAsync();
        Assert.False(await AcceptsAsync(app, Guid.CreateVersion7()));
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false);

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(new Uri(app.Urls.Single()), "/api/v1/buildings/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<BuildingStatusResult> PatchAsync(HttpClient client, string path)
    {
        using var response = await client.PatchAsync(path, null);
        var payload = await response.Content.ReadAsStringAsync();
        output.WriteLine($"PATCH /api/v1/buildings/{path} → {(int)response.StatusCode} {payload}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BuildingStatusResult>())!;
    }

    private async Task<ApiError> AssertErrorAsync(HttpClient client, string path, HttpStatusCode status, string code)
    {
        using var response = await client.PatchAsync(path, null);
        var payload = await response.Content.ReadAsStringAsync();
        output.WriteLine($"PATCH /api/v1/buildings/{path} → {(int)response.StatusCode} {payload}");
        Assert.Equal(status, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal(code, error.Error);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        return error;
    }

    private static async Task<BuildingListCounters> CountersAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<BuildingListResult>(""))!.Counters;

    private static async Task<bool> AcceptsAsync(WebApplication app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMessageBus>()
            .InvokeAsync<bool>(new BuildingAcceptsNewVisitRequests(id));
    }

    private static async Task<Building> SeededAsync(WebApplication app, string code)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>().Buildings.AsNoTracking()
            .SingleAsync(row => row.Code == code);
    }

    private static async Task<Building> StateAsync(WebApplication app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>().Buildings.AsNoTracking()
            .SingleAsync(row => row.Id == id);
    }

    private static async Task<DateTimeOffset> ArchiveAsync(WebApplication app, Guid id)
    {
        var archivedAt = new DateTimeOffset(2026, 3, 1, 15, 30, 0, TimeSpan.Zero);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var building = await db.Buildings.SingleAsync(row => row.Id == id);
        var entry = db.Entry(building);
        entry.Property(row => row.Status).CurrentValue = BuildingStatus.Inactive;
        entry.Property(row => row.ArchivedAt).CurrentValue = archivedAt;
        await db.SaveChangesAsync();
        return archivedAt;
    }

    private static async Task<AuditRecord[]> AuditsAsync(WebApplication app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>().Set<AuditRecord>()
            .Where(record => record.EntityType == nameof(Building) && record.EntityId == id.ToString()
                && record.Action != "seed")
            .OrderBy(record => record.OccurredAtUtc).ToArrayAsync();
    }

    private static async Task<string> UserIdAsync(WebApplication app, string email)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        return (await db.Users.SingleAsync(row => row.Email == email)).Id.ToString();
    }
}
