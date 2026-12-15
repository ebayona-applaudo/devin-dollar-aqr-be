using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BuildingListTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/buildings";
    private const string Admin = "sysadmin@dollarcity.com";

    [Fact]
    public async Task Seed_audits_each_building_once()
    {
        await using var app = await StartAsync();
        await app.Services.SeedAccessQrAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var buildings = await db.Buildings.ToListAsync();
        var audits = await db.Set<AuditRecord>().Where(record => record.EntityType == nameof(Building)).ToListAsync();

        Assert.Equal(2, buildings.Count);
        Assert.Equal(2, audits.Count);
        foreach (var building in buildings)
        {
            var audit = Assert.Single(audits, record => record.EntityId == building.Id.ToString());
            Assert.Equal("seed", audit.Action);
            Assert.Equal(AuditChange.SystemActor, audit.Actor);
            Assert.Equal("building-seed", audit.CorrelationId);
            Assert.Null(audit.BeforeJson);
            using var after = JsonDocument.Parse(audit.AfterJson!);
            Assert.Equal(building.Code, after.RootElement.GetProperty("code").GetString());
            Assert.Equal(building.Name, after.RootElement.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Lists_seeded_buildings_and_applies_tabs_literal_filters_and_database_sorts()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var seeded = await ReadAsync(client, log: true);
        Assert.Equal(new Pagination(1, 10, 2, 1), seeded.Pagination);
        Assert.Equal(
            new[] { ("ED-001", "Eleva 460", "Calle norte 789, Centro"), ("ED-002", "Torre Murano", "Boulevard Este 321, Este") },
            seeded.Items.Select(row => (row.Code, row.Name, row.Address)));
        Assert.All(seeded.Items, row =>
        {
            Assert.Equal("ACTIVE", row.Status);
            Assert.Null(row.ArchivedAt);
            Assert.Equal(0, row.ActiveTenantCount);
            Assert.Equal("PRINCIPAL", row.Administrators[0].Type);
        });
        var byAdministrator = await ReadAsync(client, "?Administrator=HERN%C3%81NDEZ&sortBy=administrator");
        var match = Assert.Single(byAdministrator.Items);
        Assert.Equal("ED-001", match.Code);
        Assert.Equal(new[] { "Beatriz Hernández", "Andrés Díaz" },
            match.Administrators.Select(admin => $"{admin.FirstName} {admin.LastName}"));

        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<CatalogsDbContext>();
        var clock = services.GetRequiredService<IUtcClock>();
        var newBuilding = await Building.CreateAsync("Primero", "Centro",
            services.GetRequiredService<IBusinessCodeGenerator>(), clock);
        Assert.Equal("ED-003", newBuilding.Code);
        var north = await AddBuildingAsync(db, clock, 999, "Torre [Norte]", "Calle 20%_", BuildingStatus.Inactive);
        var south = await AddBuildingAsync(db, clock, 1000, "Torre Sur", "Calle 200X", BuildingStatus.Inactive);
        var archivedAt = clock.UtcNow;
        var archived = await AddBuildingAsync(db, clock, 1001, "Torre archivo", "Centro",
            BuildingStatus.Inactive, archivedAt);
        await db.SaveChangesAsync();

        var inactive = await ReadAsync(client, "?Tab=INACTIVE&SortBy=code&SortOrder=asc", log: true);
        Assert.Equal(new BuildingListCounters(2, 2, 1), inactive.Counters);
        Assert.Equal(new[] { north.Id, south.Id }, inactive.Items.Select(row => row.Id));
        var archivedItem = Assert.Single((await ReadAsync(client, "?Tab=ARCHIVED")).Items);
        Assert.Equal(archived.Id, archivedItem.Id);
        Assert.Equal("INACTIVE", archivedItem.Status);
        Assert.Equal(archivedAt, archivedItem.ArchivedAt);
        Assert.Equal(TimeSpan.Zero, archivedItem.ArchivedAt!.Value.Offset);
        var filtered = await ReadAsync(client,
            "?Tab=INACTIVE&Name=%5Bnorte%5D&Address=%25%5F&Code=999&Statuses=INACTIVE&Statuses=ACTIVE", log: true);
        Assert.Equal(inactive.Counters, filtered.Counters);
        Assert.Equal(north.Id, Assert.Single(filtered.Items).Id);
        Assert.Empty((await ReadAsync(client, "?Tab=INACTIVE&Statuses=ACTIVE")).Items);
        Assert.Equal("ED-002", (await ReadAsync(client, "?SortBy=name&SortOrder=desc")).Items[0].Code);

        await AssertInvalidAsync(client, "?PageSize=20", "pageSize", "pageSize must be one of: 10, 25, 50.");
        await AssertInvalidAsync(client, "?Statuses=MAINTENANCE", "statuses");
        await AssertInvalidAsync(client, "?Tab=OTHER", "tab");
        await AssertInvalidAsync(client, "?SortBy=administrators", "sortBy");
    }

    [Fact]
    public async Task Grants_read_only_access_and_audits_denied_access()
    {
        await using var app = await StartAsync();
        using var limited = await ClientAsync(app, "bo.limited@dollarcity.com");
        Assert.Equal(2, (await ReadAsync(limited)).Items.Length);

        const string deniedEmail = "no.role@dollarcity.com";
        using var denied = await ClientAsync(app, deniedEmail);
        using var response = await denied.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var payload = await response.Content.ReadAsStringAsync();
        output.WriteLine($"GET {Path} (no role) → 403 {payload}");
        Assert.Equal("FORBIDDEN", (await response.Content.ReadFromJsonAsync<ApiError>())!.Error);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await db.Users.SingleAsync(row => row.Email == deniedEmail);
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == user.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
    }

    [Fact]
    public async Task Serves_a_filtered_page_sorted_by_tenant_count_from_ten_thousand_buildings()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<IUtcClock>();
        foreach (var batch in Enumerable.Range(0, 10_000).Chunk(500))
        {
            foreach (var index in batch)
            {
                var building = await AddBuildingAsync(db, clock, 10_000 + index, $"Performance {index:D5}", "Centro");
                db.Entry(building).Property(row => row.ActiveTenantCount).CurrentValue = index;
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await ReadAsync(client, "?Name=warmup&SortBy=activeTenantCount");

        var start = Stopwatch.GetTimestamp();
        var result = await ReadAsync(client, "?Name=performance&SortBy=activeTenantCount&SortOrder=desc");
        var elapsed = Stopwatch.GetElapsedTime(start);
        output.WriteLine($"GET {Path}: filtered and sorted 10,000 buildings in {elapsed.TotalMilliseconds:F1} ms");
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"List took {elapsed.TotalMilliseconds:F1} ms.");
        Assert.Equal(new Pagination(1, 10, 10_000, 1000), result.Pagination);
        Assert.Equal(Enumerable.Range(9990, 10).Reverse(), result.Items.Select(row => row.ActiveTenantCount));
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false);

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<BuildingListResult> ReadAsync(HttpClient client, string query = "", bool log = false)
    {
        using var response = await client.GetAsync(Path + query);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {payload}");
        if (log)
            output.WriteLine($"GET {Path}{query} → 200 {payload}");
        return (await response.Content.ReadFromJsonAsync<BuildingListResult>())!;
    }

    private static async Task AssertInvalidAsync(HttpClient client, string query, string field, string? message = null)
    {
        using var response = await client.GetAsync(Path + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("VALIDATION_ERROR", error.Error);
        Assert.Equal(field, error.Field);
        if (message is not null)
            Assert.Equal(message, error.Message);
    }

    private static async Task<Building> AddBuildingAsync(CatalogsDbContext db, IUtcClock clock, long code,
        string name, string address, BuildingStatus status = BuildingStatus.Active, DateTimeOffset? archivedAt = null)
    {
        var building = await Building.CreateAsync(name, address, new FixtureBuildingCode(code), clock);
        var entry = db.Buildings.Add(building);
        entry.Property(row => row.Status).CurrentValue = status;
        entry.Property(row => row.ArchivedAt).CurrentValue = archivedAt;
        return building;
    }

    private sealed class FixtureBuildingCode(long code) : IBusinessCodeGenerator
    {
        public Task<string> NextAsync(BusinessCodeKind kind, DateTimeOffset? createdAt = null,
            CancellationToken cancellationToken = default) => Task.FromResult(BusinessCodeGenerator.Format(kind, code));
    }
}
