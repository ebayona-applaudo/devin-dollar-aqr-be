using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class RoleListTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/roles";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset Created = new(2026, 12, 10, 3, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Creates_role_with_catalog_grants_and_atomic_audit()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        using var catalog = await client.GetFromJsonAsync<JsonDocument>(Path + "/permissions/catalog");
        var modules = catalog!.RootElement.GetProperty("modules").EnumerateArray().ToArray();
        Assert.Equal(new[] { "ROLES_ADMINISTRATION", "USERS_ADMINISTRATION", "BUILDING_ADMINS_ADMINISTRATION",
            "VISIT_FORM_CONFIGURATION", "HISTORY", "CATALOGS" },
            modules.Select(module => module.GetProperty("code").GetString()));
        var actions = modules.SelectMany(module => module.GetProperty("actions").EnumerateArray()).ToArray();
        Assert.Equal(27, actions.Length);
        Assert.All(actions, action => Assert.False(string.IsNullOrWhiteSpace(action.GetProperty("description").GetString())));
        var update = actions.Single(action => action.GetProperty("code").GetString() == "USERS_ADMINISTRATION:UPDATE");
        Assert.Equal("USERS_ADMINISTRATION:READ", update.GetProperty("requiredPermissionCode").GetString());
        Assert.Equal("Acciones primarias", update.GetProperty("group").GetString());
        var permissionId = update.GetProperty("id").GetGuid();

        var request = new { name = "  Auditoría & Control  ", description = "  Dos\nlíneas  ", permissionIds = new[] { permissionId } };
        using var created = await client.PostAsJsonAsync(Path, request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var role = await created.Content.ReadFromJsonAsync<JsonDocument>();
        var row = role!.RootElement;
        var id = row.GetProperty("id").GetGuid();
        Assert.Equal(7, id.Version);
        Assert.Equal("Auditoría & Control", row.GetProperty("name").GetString());
        Assert.Equal("Dos\nlíneas", row.GetProperty("description").GetString());
        Assert.Equal("ACTIVE", row.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("archivedAt").ValueKind);
        Assert.Equal(1, row.GetProperty("version").GetInt32());
        Assert.False(row.GetProperty("hierarchicalProtection").GetBoolean());
        Assert.Equal(permissionId, row.GetProperty("permissionIds").EnumerateArray().Single().GetGuid());
        Assert.Contains((await ReadAsync(client)).Items, item => item.Id == id);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var actor = await db.Users.SingleAsync(user => user.Email == Admin);
        var audit = Assert.Single(await db.Set<AuditRecord>().Where(record => record.EntityId == id.ToString()).ToListAsync());
        Assert.Equal(actor.Id.ToString(), audit.Actor);
        Assert.Equal("ROLE_CREATED", audit.Action);
        Assert.Equal(TimeSpan.Zero, audit.OccurredAtUtc.Offset);
        Assert.NotNull(audit.IpAddress);
        using var after = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal("Auditoría & Control", after.RootElement.GetProperty("name").GetString());
        Assert.Equal("Dos\nlíneas", after.RootElement.GetProperty("description").GetString());
        Assert.Equal("USERS_ADMINISTRATION:UPDATE", after.RootElement.GetProperty("permissionCodes")[0].GetString());
        Assert.True(await db.RolePermissions.AnyAsync(grant => grant.RoleId == id && grant.PermissionId == permissionId));

        db.BackofficeRoles.AddRange(Role("Supervisor archivado", RoleStatus.Inactive, Created),
            Role("Supervisor inactivo", RoleStatus.Inactive), Role("ZZ U08.3 activo"));
        await db.SaveChangesAsync();
        using var activeCatalog = await client.GetFromJsonAsync<JsonDocument>(Path + "/catalog");
        var options = activeCatalog!.RootElement.GetProperty("roles").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Auditoría & Control", options);
        Assert.DoesNotContain("Supervisor archivado", options);
        Assert.DoesNotContain("Supervisor inactivo", options);
        Assert.Equal("ZZ U08.3 activo", options[^1]);

        using var duplicate = await client.PostAsJsonAsync(Path, request with { name = "SUPERVISOR ARCHIVADO" });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var error = (await duplicate.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("VALIDATION_ERROR", error.Error);
        Assert.Equal("name", error.Field);
        Assert.Equal("El nombre de rol 'SUPERVISOR ARCHIVADO' ya existe. Por favor ingresa otro nombre", error.Message);
        foreach (var ids in new[] { Array.Empty<Guid>(), new[] { Guid.Empty } })
        {
            using var invalid = await client.PostAsJsonAsync(Path, request with { name = "Inválido", permissionIds = ids });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("permissionIds", (await invalid.Content.ReadFromJsonAsync<ApiError>())!.Field);
        }

        var racing = request with { name = "U08.3 concurrente" };
        var responses = await Task.WhenAll(client.PostAsJsonAsync(Path, racing),
            client.PostAsJsonAsync(Path, racing with { name = "U08.3 CONCURRENTE" }));
        Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.BadRequest },
            responses.Select(response => response.StatusCode).Order());
        foreach (var response in responses)
        {
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.BadRequest)
                    Assert.Equal("name", (await response.Content.ReadFromJsonAsync<ApiError>())!.Field);
            }
        }
        Assert.Equal(1, await db.BackofficeRoles.CountAsync(item => item.Name == racing.name));

        using var limited = await ClientAsync(app, Limited);
        using var denied = await limited.PostAsJsonAsync(Path, request with { name = "No autorizado" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.StartsWith("No tiene permisos para", (await denied.Content.ReadFromJsonAsync<ApiError>())!.Message);
        Assert.False(await db.BackofficeRoles.AnyAsync(item => item.Name == "No autorizado" || item.Name == "Inválido"));
        var limitedActor = await db.Users.SingleAsync(user => user.Email == Limited);
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limitedActor.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains("ROLES_ADMINISTRATION:CREATE")));
    }

    [Fact]
    public async Task Lists_roles_with_validated_server_paging_filters_and_permission()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();

        var alreadyActive = await db.BackofficeRoles.CountAsync(role => role.Status == RoleStatus.Active);
        db.BackofficeRoles.AddRange(Enumerable.Range(0, 30 - alreadyActive)
            .Select(index => Role($"U28.1 fixture {index:D2}")));
        db.BackofficeRoles.AddRange(Role("Inactive fixture", RoleStatus.Inactive),
            Role("Archived fixture", RoleStatus.Active, Created));
        await db.SaveChangesAsync();

        var first = await ReadAsync(client);
        Assert.Equal(new Pagination(1, 10, 30, 3), first.Pagination);
        Assert.Equal(10, first.Items.Length);
        Assert.Equal(new RoleListCounters(30, 1, 1), first.Counters);
        Assert.Equal(new Pagination(9, 10, 30, 3), (await ReadAsync(client, "?page=9")).Pagination);
        Assert.Empty((await ReadAsync(client, "?page=9")).Items);
        var archived = Assert.Single((await ReadAsync(client, "?tAB=ARCHIVED")).Items);
        Assert.Equal("ACTIVE", archived.Status);
        Assert.Equal(Created, archived.ArchivedAt);
        Assert.True(Assert.Single((await ReadAsync(client, "?Name=Administrador%20del%20Sistema")).Items)
            .HierarchicalProtection);

        var ids = new HashSet<Guid>();
        var names = new List<string>();
        for (var page = 1; page <= 3; page++)
        {
            var batch = await ReadAsync(client, $"?pAGE={page}&SortBy=name&SortOrder=asc&Name=U28.1%20fixture");
            Assert.Equal(30 - alreadyActive, batch.Pagination.TotalRecords);
            Assert.Equal(first.Counters, batch.Counters);
            foreach (var row in batch.Items)
            {
                Assert.True(ids.Add(row.Id));
                names.Add(row.Name);
            }
        }
        Assert.Equal(30 - alreadyActive, ids.Count);
        Assert.Equal(names.Order(StringComparer.OrdinalIgnoreCase), names);

        await AssertInvalidAsync(client, "?PageSize=20", "pageSize", "pageSize must be one of: 10, 25, 50.");
        await AssertInvalidAsync(client, "?Page=0", "page", "page must be 1 or more.");
        await AssertInvalidAsync(client, "?SortBy=unknown", "sortBy");
        await AssertInvalidAsync(client, "?CreatedFrom=2026-12-10&CreatedTo=2026-12-01", "createdFrom");
        await AssertInvalidAsync(client, "?MinActiveUserCount=-1", "minActiveUserCount");
        await AssertInvalidAsync(client, "?MinActiveUserCount=4&MaxActiveUserCount=2", "minActiveUserCount");
        await AssertInvalidAsync(client, "?Tab=OTHER", "tab");
        await AssertInvalidAsync(client, "?SortOrder=other", "sortOrder");
        Assert.Empty((await ReadAsync(client, "?Name=zzz-no-match")).Items);

        var bodega = Role("Bodega [Fake]");
        var supervisor = Role("Supervisor");
        var percentages = Role("Ventas 20%_");
        db.BackofficeRoles.AddRange(bodega, supervisor, percentages, Role("Bodega A"), Role("Ventas"));
        AddUsers(db, bodega, 2);
        AddUsers(db, supervisor, 3);
        AddUsers(db, percentages, 5);
        AddUsers(db, bodega, 1, UserStatus.Inactive);
        await db.SaveChangesAsync();
        Assert.Equal(bodega.Id, Assert.Single((await ReadAsync(client, "?Name=%5BFake%5D")).Items).Id);
        Assert.Equal(percentages.Id, Assert.Single((await ReadAsync(client, "?Name=%25")).Items).Id);
        Assert.Equal(percentages.Id, Assert.Single((await ReadAsync(client, "?Name=%5F")).Items).Id);
        Assert.Contains((await ReadAsync(client, "?Name=superv")).Items, item => item.Id == supervisor.Id);
        var counts = await ReadAsync(client, "?MinActiveUserCount=3&SortBy=activeUserCount&SortOrder=asc");
        Assert.Equal(
            new[] { (supervisor.Id, 3), (percentages.Id, 5) },
            counts.Items.Where(row => new[] { supervisor.Id, percentages.Id, bodega.Id }.Contains(row.Id))
                .Select(row => (row.Id, row.ActiveUserCount)));
        var bounded = await ReadAsync(client, "?MinActiveUserCount=3&MaxActiveUserCount=3&Name=Supervisor");
        Assert.Equal(supervisor.Id, Assert.Single(bounded.Items).Id);

        const string dateFilter = "?Name=%5BFake%5D&CreatedFrom=2026-12-09&CreatedTo=2026-12-09";
        var dated = Assert.Single((await ReadAsync(client, dateFilter, "-6")).Items);
        Assert.Equal(Created, dated.CreatedAt);
        Assert.Equal(TimeSpan.Zero, dated.CreatedAt.Offset);
        Assert.Empty((await ReadAsync(client, dateFilter)).Items);

        using var limited = await ClientAsync(app, Limited);
        using var denied = await limited.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("FORBIDDEN", (await denied.Content.ReadFromJsonAsync<ApiError>())!.Error);
        var limitedUser = await db.Users.SingleAsync(user => user.Email == Limited);
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limitedUser.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
    }

    [Fact]
    public async Task Browses_roles_by_tab_with_active_holder_counts_and_versioned_unique_names()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var before = (await ReadAsync(client)).Counters;

        var active = Role("U08.1 active");
        var inactive = Role("U08.1 inactive", RoleStatus.Inactive);
        var archived = Role("U08.1 archived", RoleStatus.Inactive, Created);
        db.BackofficeRoles.AddRange(active, inactive, archived);
        AddUsers(db, active, 2);
        AddUsers(db, active, 1, UserStatus.Inactive);
        AddUsers(db, archived, 1);
        await db.SaveChangesAsync();

        var expected = new RoleListCounters(before.Active + 1, before.Inactive + 1, before.Archived + 1);
        foreach (var (tab, role) in new[] { ("ACTIVE", active), ("INACTIVE", inactive), ("ARCHIVED", archived) })
        {
            var page = await ReadAsync(client, $"?tab={tab}&name=U08.1");
            Assert.Equal(expected, page.Counters);
            Assert.Equal(role.Id, Assert.Single(page.Items).Id);
        }
        Assert.Equal(2, Assert.Single((await ReadAsync(client, "?name=U08.1%20active")).Items).ActiveUserCount);
        Assert.Equal(1, (await db.BackofficeRoles.AsNoTracking().SingleAsync(role => role.Id == active.Id)).Version);

        db.BackofficeRoles.Add(Role("u08.1 ACTIVE"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Serves_a_filtered_sorted_page_from_ten_thousand_roles_in_under_two_seconds()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        foreach (var batch in Enumerable.Range(0, 10_000).Chunk(1000))
        {
            db.BackofficeRoles.AddRange(batch.Select(index =>
                new BackofficeRole($"U28.1 perf {index:D5}", "", RoleStatus.Active, false, Created.AddSeconds(index))));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await ReadAsync(client, "?Name=U28.1%20warmup&SortBy=createdAt");

        var start = Stopwatch.GetTimestamp();
        var result = await ReadAsync(client, "?Name=U28.1%20perf&SortBy=createdAt&SortOrder=desc");
        var elapsed = Stopwatch.GetElapsedTime(start);
        output.WriteLine($"10,000 roles: {elapsed.TotalMilliseconds:F1} ms");
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"List took {elapsed.TotalMilliseconds:F1} ms.");
        Assert.Equal(new Pagination(1, 10, 10_000, 1000), result.Pagination);
        Assert.Equal(10, result.Items.Length);
        Assert.Equal("U28.1 perf 09999", result.Items[0].Name);
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false, mapEndpoints: app => app.MapRoleEndpoints());

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static BackofficeRole Role(string name, RoleStatus status = RoleStatus.Active,
        DateTimeOffset? archivedAt = null) => new(name, "", status, false, Created, archivedAt: archivedAt);

    private static void AddUsers(IdentityAccessDbContext db, BackofficeRole role, int count,
        UserStatus status = UserStatus.Active)
    {
        for (var index = 0; index < count; index++)
        {
            var user = new User($"{role.Id}-{status}-{index}@example.test", "Fixture", "User", null,
                UserOrigin.External, status);
            user.AssignRole(role);
            db.Users.Add(user);
        }
    }

    private static async Task<RoleListResult> ReadAsync(HttpClient client, string query = "", string? offset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path + query);
        if (offset is not null)
            request.Headers.Add("x-offset", offset);
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<RoleListResult>())!;
    }

    private static async Task AssertInvalidAsync(HttpClient client, string query, string field, string? message = null)
    {
        using var response = await client.GetAsync(Path + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("VALIDATION_ERROR", error.Error);
        Assert.Equal(field, error.Field);
        var detail = Assert.Single(error.Fields);
        Assert.Equal(field, detail.Field);
        if (message is not null)
        {
            Assert.Equal(message, error.Message);
            Assert.Equal(message, detail.Message);
        }
    }
}
