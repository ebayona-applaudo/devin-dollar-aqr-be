using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class HikCentralProfileCatalogTests(BackendFixtures fixtures)
{
    private const string Path = "/api/v1/hik-central-profiles";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset SyncedAt = new(2025, 11, 1, 19, 20, 0, TimeSpan.Zero);

    [Fact]
    public async Task Lists_seed_and_live_updates_by_section_with_server_paging()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        db.HikCentralProfiles.AddRange(
            Profile("1", "Pluma"), Profile("2", "Molinete"), Profile("3", "Visitantes_SalaReuniones"),
            Profile("4", "Visitantes_Showroom"), Profile("5", "Visitantes_SalaConferencias"));
        await db.SaveChangesAsync();

        var exempt = await ReadAsync(client, "NO_APPROVER_REQUIRED");
        Assert.Equal("NO_APPROVER_REQUIRED", exempt.Section);
        Assert.Equal(new[] { "Molinete", "Pluma" }, exempt.Items.Select(row => row.Name));
        Assert.All(exempt.Items, row =>
        {
            Assert.Equal("NO_APPROVER_REQUIRED", row.Classification);
            Assert.False(row.RequiresApprover);
        });
        Assert.Null(exempt.Sync.LastSyncedAt);

        var unassigned = await ReadAsync(client, "WITHOUT_MAIN");
        Assert.Equal(new[] { "Visitantes_SalaConferencias", "Visitantes_SalaReuniones", "Visitantes_Showroom" },
            unassigned.Items.Select(row => row.Name));
        Assert.All(unassigned.Items, row =>
        {
            Assert.Equal("WITHOUT_APPROVER", row.Classification);
            Assert.True(row.RequiresApprover);
            Assert.Null(row.MainApprover);
            Assert.Null(row.BackupApprover);
            Assert.Equal(7, row.Id.Version);
        });
        Assert.Equal("N/A", unassigned.Items[0].SchedulesText);
        Assert.Empty((await ReadAsync(client, "WITH_MAIN")).Items);

        var pluma = await db.HikCentralProfiles.SingleAsync(profile => profile.HikCentralId == "1");
        pluma.Name = " PLUMA ";
        var extra = Enumerable.Range(1, 30).Select(index => Profile($"fixture-{index}", $"Test {index:D2}")).ToArray();
        db.HikCentralProfiles.AddRange(extra);
        db.HikCentralProfiles.AddRange(Profile("bodega", "Bodega"), Profile("deleted", "Deleted",
            HikCentralProfileSyncState.DeletedInHikCentral));
        db.HikCentralExemptProfileNames.Add(new HikCentralExemptProfileName { Name = "bodega" });
        db.HikCentralProfileSyncRuns.AddRange(Run(SyncedAt, HikCentralSyncResult.Success),
            Run(SyncedAt.AddDays(1), HikCentralSyncResult.Error));
        await db.SaveChangesAsync();

        var page = await ReadAsync(client, "WITHOUT_MAIN");
        Assert.Equal(new Pagination(1, 10, 33, 4), page.Pagination);
        Assert.Equal(10, page.Items.Length);
        Assert.Equal("Test 01", page.Items[0].Name);
        Assert.Equal(SyncedAt, page.Sync.LastSyncedAt);
        Assert.Equal(TimeSpan.Zero, page.Sync.LastSyncedAt!.Value.Offset);
        var descending = await ReadAsync(client, "WITHOUT_MAIN&Page=2&PageSize=25&SortOrder=desc");
        Assert.Equal(new Pagination(2, 25, 33, 2), descending.Pagination);
        Assert.Equal("Test 08", descending.Items[0].Name);
        var liveExempt = await ReadAsync(client, "NO_APPROVER_REQUIRED");
        Assert.Equal(new[] { "Bodega", "Molinete", " PLUMA " }, liveExempt.Items.Select(row => row.Name).OrderBy(name => name.Trim()));
        Assert.Empty((await ReadAsync(client, "WITH_MAIN")).Items);

        await InvalidAsync(client, "", "section");
        await InvalidAsync(client, "?Section=OTHER", "section");
        await InvalidAsync(client, "?Section=WITHOUT_MAIN&SortBy=description", "sortBy");
        await InvalidAsync(client, "?Section=WITHOUT_MAIN&PageSize=20", "pageSize",
            "pageSize must be one of: 10, 25, 50.");
    }

    [Fact]
    public async Task Requires_catalog_permission_before_validation_and_audits_denial()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var catalogs = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        catalogs.HikCentralProfiles.AddRange(Profile("1", "Pluma"), Profile("2", "Molinete"));
        await catalogs.SaveChangesAsync();
        using var limited = await ClientAsync(app, Limited);
        Assert.Equal(2, (await ReadAsync(limited, "NO_APPROVER_REQUIRED")).Items.Length);

        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await db.Users.SingleAsync(row => row.Email == "no.role@dollarcity.com");
        var buildings = await db.Permissions.SingleAsync(row =>
            row.Module.Code == "CATALOGS" && row.Action == "READ_BUILDINGS");
        var role = new BackofficeRole("U04.1 buildings only", "", RoleStatus.Active, false, SyncedAt);
        db.BackofficeRoles.Add(role);
        db.RolePermissions.Add(new RolePermission(role.Id, buildings.Id));
        user.AssignRole(role);
        await db.SaveChangesAsync();

        using var denied = await ClientAsync(app, user.Email);
        using var response = await denied.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("No tiene permisos para Ver catálogo de perfiles de HikCentral", error.Message);
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == user.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false);

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es");
        return client;
    }

    private static async Task<HikCentralProfileListResult> ReadAsync(HttpClient client, string section) =>
        (await client.GetFromJsonAsync<HikCentralProfileListResult>($"{Path}?Section={section}"))!;

    private static async Task InvalidAsync(HttpClient client, string query, string field, string? message = null)
    {
        using var response = await client.GetAsync(Path + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal(field, error.Field);
        if (message is not null)
            Assert.Equal(message, error.Message);
    }

    private static HikCentralProfile Profile(string id, string name,
        HikCentralProfileSyncState state = HikCentralProfileSyncState.Active) => new()
    {
        HikCentralId = id, Name = name, SyncState = state, CreatedAt = SyncedAt, UpdatedAt = SyncedAt
    };

    private static HikCentralProfileSyncRun Run(DateTimeOffset endedAt, HikCentralSyncResult result) => new()
    {
        StartedAt = endedAt.AddMinutes(-1), EndedAt = endedAt, Origin = HikCentralSyncOrigin.Scheduled,
        ActorEmail = "system@accessqr", Result = result
    };
}
