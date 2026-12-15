using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api.Options;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class AreaCatalogTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string AreasPath = "/api/v1/areas";
    private const string ProfilesPath = "/api/v1/hik-central-profiles";
    private const string Admin = "sysadmin@dollarcity.com";
    private static readonly string[] Names =
        ["Bodega", "Cafetería", "Cuarto de IT", "Oficinas Administrativas", "Parqueo", "Recepción", "Sala de Juntas", "Zona de Carga"];

    [Fact]
    public async Task Startup_seed_is_idempotent_and_matches_by_id_then_name_without_deleting()
    {
        var database = fixtures.NewDatabase();
        var original = await ReadSeedAsync(database);
        Assert.Equal(Names, original.Select(area => area.Name));
        Assert.All(original, area =>
        {
            Assert.Equal(7, area.Id.Version);
            Assert.Equal(TimeSpan.Zero, area.CreatedAt.Offset);
            Assert.Equal(area.CreatedAt, area.UpdatedAt);
        });
        Assert.Equal(original, await ReadSeedAsync(database));

        var parking = original.Single(area => area.Name == "Parqueo");
        var path = Path.GetTempFileName();
        try
        {
            var file = new[] { new { id = Guid.CreateVersion7(), name = " bodega " }, new { id = parking.Id, name = " Estacionamiento " } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(file));
            var updated = await ReadSeedAsync(database, path);
            Assert.Equal(original.Length, updated.Length);
            Assert.All(original.Where(area => area.Id != parking.Id), area => Assert.Contains(area, updated));
            var renamed = updated.Single(area => area.Id == parking.Id);
            Assert.Equal("Estacionamiento", renamed.Name);
            Assert.Equal(parking.CreatedAt, renamed.CreatedAt);
            Assert.True(renamed.UpdatedAt > parking.UpdatedAt);
            Assert.Equal(updated, await ReadSeedAsync(database, path));
            output.WriteLine("Startup: 8 default areas; restart unchanged; case-insensitive match kept Bodega; Parqueo renamed by ID; omitted areas retained.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Startup_seed_can_reuse_the_old_name_of_an_area_renamed_in_the_same_file()
    {
        var database = fixtures.NewDatabase();
        var original = await ReadSeedAsync(database);
        var parking = original.Single(area => area.Name == "Parqueo");
        var newId = Guid.CreateVersion7();
        var path = Path.GetTempFileName();
        try
        {
            var file = new[] { new { id = newId, name = "Parqueo" }, new { id = parking.Id, name = "Estacionamiento" } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(file));
            var updated = await ReadSeedAsync(database, path);
            Assert.Equal(original.Length + 1, updated.Length);
            Assert.Equal(newId, updated.Single(area => area.Name == "Parqueo").Id);
            Assert.Equal(parking.Id, updated.Single(area => area.Name == "Estacionamiento").Id);
            Assert.Equal(updated, await ReadSeedAsync(database, path));

            await using var app = await StartAsync(database, path);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
            var audit = await db.Set<AuditRecord>().Where(row => row.EntityType == nameof(Area) &&
                (row.EntityId == parking.Id.ToString() || row.EntityId == newId.ToString())).ToArrayAsync();
            Assert.Equal(3, audit.Length);
            Assert.All(audit, row =>
            {
                Assert.Equal(AuditChange.SystemActor, row.Actor);
                Assert.Equal("seed", row.Action);
                Assert.Equal("area-seed", row.CorrelationId);
            });
            var added = Assert.Single(audit, row => row.EntityId == newId.ToString());
            Assert.Null(added.BeforeJson);
            Assert.Equal("Parqueo", ReadAuditName(added.AfterJson!));
            var renamed = Assert.Single(audit, row => row.EntityId == parking.Id.ToString() && row.BeforeJson is not null);
            Assert.Equal("Parqueo", ReadAuditName(renamed.BeforeJson!));
            Assert.Equal("Estacionamiento", ReadAuditName(renamed.AfterJson!));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("""[{ "id": "01a27b6b-0a48-760e-a8e3-0e5f04f24333", "name": "New name" }, { "id": "01a27b6b-0a49-7ed4-b04c-1851c813c26b", "name": " new NAME " }]""",
        "duplicate area name 'new NAME' in entry 2")]
    [InlineData("""[{ "id": "01a27b6b-0a48-760e-a8e3-0e5f04f24333", "name": "New name" }, { "name": " " }]""",
        "entry 2 has a blank")]
    [InlineData("[invalid", "invalid JSON at '$[0]'")]
    [InlineData(null, "the file could not be read")]
    public async Task Invalid_seed_fails_startup_without_changing_areas(string? contents, string message)
    {
        var database = fixtures.NewDatabase();
        await using var app = await StartAsync(database);
        var before = await SnapshotAsync(app);
        var path = Path.GetTempFileName();
        try
        {
            if (contents is null)
                File.Delete(path);
            else
                await File.WriteAllTextAsync(path, contents);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(database, path));
            Assert.Contains(path, error.Message);
            Assert.Contains(message, error.Message);
            Assert.Equal(before, await SnapshotAsync(app));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Catalog_and_options_list_stored_labels_and_catalog_audits_missing_permission()
    {
        await using var app = await StartAsync(fixtures.NewDatabase());
        using var client = await ClientAsync(app, Admin);
        var areas = await ListAsync(client, AreasPath);
        Assert.Equal(Names, areas.Select(area => area.Name));
        Assert.Equal("Cafetería", Assert.Single(await ListAsync(client, AreasPath + "?nameFilter=CAFETERIA")).Name);
        foreach (var literal in new[] { "%", "_", "[", "]" })
            Assert.Empty(await ListAsync(client, AreasPath + "?nameFilter=" + Uri.EscapeDataString(literal)));

        var expected = areas.Select(area => new OptionItem(area.Id.ToString(), area.Name)).ToArray();
        foreach (var language in new[] { "es", "en" })
        {
            client.DefaultRequestHeaders.AcceptLanguage.Clear();
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
            Assert.Equal(expected, await client.GetFromJsonAsync<OptionItem[]>("/api/v1/options/areas"));
        }

        const string deniedEmail = "no.role@dollarcity.com";
        using var denied = await ClientAsync(app, deniedEmail);
        using var response = await denied.GetAsync(AreasPath);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var userId = await db.Users.Where(user => user.Email == deniedEmail).Select(user => user.Id).SingleAsync();
        Assert.True(await db.Set<AuditRecord>().AnyAsync(row => row.Actor == userId.ToString() &&
            row.Action == "ACCESS_DENIED" && row.AfterJson!.Contains(AreasPath)));
        output.WriteLine($"GET {AreasPath} and /api/v1/options/areas (es/en): {string.Join(", ", Names)}; denied user: 403 + audit.");
    }

    [Fact]
    public async Task Real_HikCentral_mock_sync_keeps_area_rows_when_unchanged_renamed_deleted_and_reactivated()
    {
        using var mock = await fixtures.CreateMockClientAsync();
        await ResetAsync(mock, "default");
        try
        {
            await using var app = await StartAsync(fixtures.NewDatabase(), hikCentral: true);
            using var client = await ClientAsync(app, Admin);
            Assert.Equal(5, (await SyncAsync(client)).Counters.New);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
            var profileId = await db.HikCentralProfiles.Where(row => row.HikCentralId == "4").Select(row => row.Id).SingleAsync();
            var noAreaProfileId = await db.HikCentralProfiles.Where(row => row.HikCentralId == "3").Select(row => row.Id).SingleAsync();
            var areaIds = await db.Areas.Where(area => area.Name == "Bodega" || area.Name == "Parqueo")
                .OrderBy(area => area.Name).Select(area => area.Id).ToArrayAsync();
            var assignedAt = scope.ServiceProvider.GetRequiredService<IUtcClock>().UtcNow;
            db.ProfileAreas.AddRange(areaIds.Select(id => new ProfileArea { ProfileId = profileId, AreaId = id, AssignedAt = assignedAt }));
            await db.SaveChangesAsync();
            var areas = scope.ServiceProvider.GetRequiredService<GetProfileAreas>();

            var unchanged = await SyncAsync(client);
            Assert.Contains("Visitantes_Showroom", unchanged.Profiles.Unchanged);
            await AssertAssignmentsAsync("unchanged", unchanged.RunId, visible: true);

            await ResetAsync(mock, "area-profile-renamed");
            var renamed = await SyncAsync(client);
            Assert.Equal("Visitantes_Showroom_Nuevo", Assert.Single(renamed.Profiles.Updated));
            Assert.Equal("Visitantes_Showroom_Nuevo", await db.HikCentralProfiles.Where(row => row.Id == profileId)
                .Select(row => row.Name).SingleAsync());
            await AssertAssignmentsAsync("renamed", renamed.RunId, visible: true);

            await ResetAsync(mock, "area-profile-removed");
            var deleted = await SyncAsync(client);
            Assert.Equal("Visitantes_Showroom_Nuevo", Assert.Single(deleted.Profiles.Deleted));
            Assert.Equal(HikCentralProfileSyncState.DeletedInHikCentral, await db.HikCentralProfiles
                .Where(row => row.Id == profileId).Select(row => row.SyncState).SingleAsync());
            await AssertAssignmentsAsync("soft-deleted", deleted.RunId, visible: false);

            await ResetAsync(mock, "default");
            var reactivated = await SyncAsync(client);
            Assert.Equal("Visitantes_Showroom", Assert.Single(reactivated.Profiles.New));
            await AssertAssignmentsAsync("reactivated", reactivated.RunId, visible: true);
            var active = (await client.GetFromJsonAsync<HikCentralProfileListResult>(
                ProfilesPath + "?section=WITHOUT_MAIN"))!;
            var restored = Assert.Single(active.Items, row => row.Id == profileId);
            Assert.Equal("WITHOUT_APPROVER", restored.Classification);
            Assert.Null(restored.MainApprover);
            Assert.Null(restored.BackupApprover);
            var grouped = await areas.HandleAsync([profileId, noAreaProfileId, profileId], default);
            Assert.Equal(2, grouped.Count);
            Assert.Equal(areaIds, grouped[profileId].Select(area => area.Id));
            Assert.Empty(grouped[noAreaProfileId]);
            Assert.False(await db.Set<AuditRecord>().AnyAsync(row => row.EntityType == nameof(ProfileArea) ||
                row.Action.Contains("PROFILE_AREA")));

            async Task AssertAssignmentsAsync(string state, Guid runId, bool visible)
            {
                var stored = await (from link in db.ProfileAreas.AsNoTracking()
                                    join area in db.Areas on link.AreaId equals area.Id
                                    where link.ProfileId == profileId
                                    orderby area.Name
                                    select new { area.Id, area.Name, link.AssignedAt }).ToArrayAsync();
                Assert.Equal(areaIds, stored.Select(row => row.Id));
                Assert.All(stored, row => Assert.Equal(assignedAt, row.AssignedAt));
                var listed = await areas.HandleAsync(profileId, default);
                Assert.Equal(visible ? areaIds : [], listed.Select(area => area.Id));
                output.WriteLine($"POST {ProfilesPath}/sync {runId}: {state}; SQL assignments [{string.Join(", ", stored.Select(row => row.Name))}]; visible={listed.Count}.");
            }
        }
        finally
        {
            await ResetAsync(mock, "default");
        }
    }

    private async Task<AreaSnapshot[]> ReadSeedAsync(string database, string? path = null)
    {
        await using var app = await StartAsync(database, path);
        return await SnapshotAsync(app);
    }

    private static async Task<AreaSnapshot[]> SnapshotAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        return await db.Areas.OrderBy(area => area.Name)
            .Select(area => new AreaSnapshot(area.Id, area.Name, area.CreatedAt, area.UpdatedAt)).ToArrayAsync();
    }

    private Task<WebApplication> StartAsync(string database, string? path = null, bool hikCentral = false)
    {
        var settings = new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority };
        if (path is not null)
            settings["Areas:SeedFile"] = path;
        if (hikCentral)
        {
            settings["HikCentral:BaseUrl"] = fixtures.MockBaseUrl.ToString();
            settings["HikCentral:AppKey"] = BackendFixtures.MockAppKey;
            settings["HikCentral:AppSecret"] = BackendFixtures.MockAppSecret;
            settings["HikCentral:TrustDevelopmentCertificate"] = "true";
        }
        return BackendHost.StartAsync(database, settings: settings, useTestServer: false,
            configureServices: services => services.AddOptionLists(), mapEndpoints: app => app.MapOptionListEndpoints());
    }

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<AreaItem[]> ListAsync(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<AreaResponse>(path))!.Areas;

    private static string? ReadAuditName(string json)
    {
        using var data = JsonDocument.Parse(json);
        return data.RootElement.GetProperty("name").GetString();
    }

    private static async Task ResetAsync(HttpClient mock, string seed)
    {
        using var response = await mock.PostAsJsonAsync("/mock/reset", new { seed });
        response.EnsureSuccessStatusCode();
    }

    private static async Task<HikCentralProfileSyncResponse> SyncAsync(HttpClient client)
    {
        using var response = await client.PostAsync(ProfilesPath + "/sync", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<HikCentralProfileSyncResponse>())!;
        Assert.Equal("SUCCESS", result.Status);
        return result;
    }

    private sealed record AreaResponse(AreaItem[] Areas);
    private sealed record AreaSnapshot(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}
