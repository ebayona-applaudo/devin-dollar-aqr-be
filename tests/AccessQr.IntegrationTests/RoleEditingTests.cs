using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class RoleEditingTests(BackendFixtures fixtures)
{
    private const string RolesPath = "/api/v1/roles";
    private const string PermissionsPath = "/api/v1/me/permissions";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private const string ReadRoles = "ROLES_ADMINISTRATION:READ";
    private const string UpdateRoles = "ROLES_ADMINISTRATION:UPDATE";
    private const string ReadBuildings = "CATALOGS:READ_BUILDINGS";
    private const string ReadUsers = "USERS_ADMINISTRATION:READ";
    private static readonly DateTimeOffset Created = new(2026, 12, 10, 3, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Modified = Created.AddDays(1);

    [Fact]
    public async Task Reads_role_details_and_returns_not_found_for_unknown_ids()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var grant = await PermissionAsync(db, ReadBuildings);
        var role = await AddRoleAsync(db, "Supervisor", grant, isProtected: true);
        using var client = await ClientAsync(app);

        var details = await ReadAsync(client, role.Id);
        Assert.Equal(role.Id, details.Id);
        Assert.Equal(role.Name, details.Name);
        Assert.Equal(role.Description, details.Description);
        Assert.Equal("ACTIVE", details.Status);
        Assert.Null(details.ArchivedAt);
        Assert.Equal(Created, details.CreatedAt);
        Assert.Equal(TimeSpan.Zero, details.CreatedAt.Offset);
        Assert.Equal(Created, details.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, details.UpdatedAt.Offset);
        Assert.Equal(1, details.Version);
        Assert.True(details.HierarchicalProtection);
        Assert.Equal([grant], details.PermissionIds);

        var unknown = $"{RolesPath}/{Guid.CreateVersion7()}";
        using var readMissing = await client.GetAsync(unknown);
        await AssertErrorAsync(readMissing, HttpStatusCode.NotFound, "ROLE_NOT_FOUND", "Rol no encontrado");
        using var editMissing = await client.PatchAsJsonAsync(unknown, new EditRoleRequest(null, null, [], 0));
        await AssertErrorAsync(editMissing, HttpStatusCode.NotFound, "ROLE_NOT_FOUND", "Rol no encontrado");
    }

    [Fact]
    public async Task Edits_active_role_and_records_audit_details_and_grant_difference()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var removed = await PermissionAsync(db, ReadBuildings);
        var added = await PermissionAsync(db, ReadUsers);
        var retained = await PermissionAsync(db, ReadRoles);
        var role = await AddRoleAsync(db, "Supervisor", removed, isProtected: true);
        db.RolePermissions.Add(new RolePermission(role.Id, retained));
        await db.SaveChangesAsync();
        using var client = await ClientAsync(app);

        using var response = await PatchAsync(client, role.Id, new("Supervisor de piso", "Descripción nueva", [added, retained], 1));
        var edited = await ReadDetailsAsync(response);
        Assert.Equal("Supervisor de piso", edited.Name);
        Assert.Equal("Descripción nueva", edited.Description);
        Assert.Equal(2, edited.Version);
        Assert.Equal(Created, edited.CreatedAt);
        Assert.Equal(Modified, edited.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, edited.UpdatedAt.Offset);
        Assert.Equal("ACTIVE", edited.Status);
        Assert.Null(edited.ArchivedAt);
        Assert.True(edited.HierarchicalProtection);
        Assert.Equal(new[] { added, retained }.Order(), edited.PermissionIds.Order());
        AssertSameRole(edited, await ReadAsync(client, role.Id));

        var record = Assert.Single(await RoleAudits(db, role.Id).ToArrayAsync());
        var actor = await db.Users.SingleAsync(user => user.Email == Admin);
        Assert.Equal(actor.Id.ToString(), record.Actor);
        Assert.Equal("ROLE_UPDATED", record.Action);
        Assert.Equal(nameof(BackofficeRole), record.EntityType);
        Assert.Equal(Modified, record.OccurredAtUtc);
        Assert.Equal(TimeSpan.Zero, record.OccurredAtUtc.Offset);
        Assert.Equal(IPAddress.Loopback, IPAddress.Parse(record.IpAddress!));
        using var before = JsonDocument.Parse(record.BeforeJson!);
        Assert.Equal(role.Name, before.RootElement.GetProperty("name").GetString());
        Assert.Equal(role.Description, before.RootElement.GetProperty("description").GetString());
        Assert.Equal(ReadBuildings, before.RootElement.GetProperty("permissionCodesRemoved").EnumerateArray().Single().GetString());
        using var after = JsonDocument.Parse(record.AfterJson!);
        Assert.Equal(edited.Name, after.RootElement.GetProperty("name").GetString());
        Assert.Equal(edited.Description, after.RootElement.GetProperty("description").GetString());
        Assert.Equal(ReadUsers, after.RootElement.GetProperty("permissionCodesAdded").EnumerateArray().Single().GetString());
    }

    [Fact]
    public async Task Rejects_case_insensitive_duplicate_even_when_archived_but_accepts_unchanged_inactive_role()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var grant = await PermissionAsync(db, ReadBuildings);
        await AddRoleAsync(db, "Supervisor", grant, RoleStatus.Inactive, archivedAt: Created);
        var auditor = await AddRoleAsync(db, "Auditor", grant, RoleStatus.Inactive);
        using var client = await ClientAsync(app);

        using var duplicate = await PatchAsync(client, auditor.Id, new("SUPERVISOR", auditor.Description, [grant], 1));
        var error = await AssertErrorAsync(duplicate, HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "El nombre de rol 'SUPERVISOR' ya existe en otro rol. Por favor ingresa otro nombre");
        Assert.Equal("name", error.Field);
        Assert.Empty(await RoleAudits(db, auditor.Id).ToArrayAsync());

        using var unchanged = await PatchAsync(client, auditor.Id, new(auditor.Name, auditor.Description, [grant], 1));
        var result = await ReadDetailsAsync(unchanged);
        Assert.Equal("INACTIVE", result.Status);
        Assert.Equal(auditor.Name, result.Name);
        Assert.Equal(auditor.Description, result.Description);
        Assert.Equal(Created, result.CreatedAt);
        Assert.Equal(Modified, result.UpdatedAt);
        Assert.Equal(2, result.Version);
        Assert.Equal([grant], result.PermissionIds);
    }

    [Fact]
    public async Task Concurrent_writes_have_one_winner_and_stale_edits_do_not_validate_or_change_the_role()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var oldGrant = await PermissionAsync(db, ReadBuildings);
        var newGrant = await PermissionAsync(db, ReadUsers);
        var role = await AddRoleAsync(db, "Supervisor", oldGrant);
        using var client = await ClientAsync(app);
        var responses = await Task.WhenAll(
            PatchAsync(client, role.Id, new("Supervisor A", role.Description, [newGrant], 1)),
            PatchAsync(client, role.Id, new("Supervisor B", role.Description, [newGrant], 1)));
        using var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        using var loser = Assert.Single(responses, response => response.StatusCode != HttpStatusCode.OK);
        var saved = await ReadDetailsAsync(winner);
        Assert.Equal(2, saved.Version);
        const string message = "El rol fue actualizado por otro usuario. Los cambios no pueden ser guardados";
        await AssertErrorAsync(loser, HttpStatusCode.Conflict, "ROLE_VERSION_CONFLICT", message);
        using var stale = await PatchAsync(client, role.Id, new(null, null, [], 1));
        await AssertErrorAsync(stale, HttpStatusCode.Conflict, "ROLE_VERSION_CONFLICT", message);
        AssertSameRole(saved, await ReadAsync(client, role.Id));
        Assert.Single(await RoleAudits(db, role.Id).ToArrayAsync());
    }

    [Fact]
    public async Task Rejects_empty_and_unknown_permissions_without_saving()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var grant = await PermissionAsync(db, ReadBuildings);
        var role = await AddRoleAsync(db, "Supervisor", grant);
        using var client = await ClientAsync(app);
        var before = await ReadAsync(client, role.Id);

        using var empty = await PatchAsync(client, role.Id, new(role.Name, role.Description, [], 1));
        Assert.Equal("permissionIds", (await AssertErrorAsync(empty, HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "Seleccione al menos un permiso")).Field);
        using var unknown = await PatchAsync(client, role.Id, new(role.Name, role.Description, [Guid.CreateVersion7()], 1));
        Assert.Equal("permissionIds", (await AssertErrorAsync(unknown, HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "Seleccione permisos del catálogo")).Field);
        AssertSameRole(before, await ReadAsync(client, role.Id));
        Assert.Empty(await RoleAudits(db, role.Id).ToArrayAsync());
    }

    [Fact]
    public async Task Archived_role_can_be_read_but_cannot_be_edited_even_with_wrong_version()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var grant = await PermissionAsync(db, ReadBuildings);
        var role = await AddRoleAsync(db, "Archivado", grant, RoleStatus.Inactive, archivedAt: Modified);
        using var client = await ClientAsync(app);
        var before = await ReadAsync(client, role.Id);
        Assert.Equal("INACTIVE", before.Status);
        Assert.Equal(Modified, before.ArchivedAt);
        Assert.Equal(TimeSpan.Zero, before.ArchivedAt!.Value.Offset);

        using var response = await PatchAsync(client, role.Id, new("No guardado", role.Description, [grant], 0));
        await AssertErrorAsync(response, HttpStatusCode.Conflict, "ROLE_ARCHIVED", "Los roles archivados no pueden editarse.");
        AssertSameRole(before, await ReadAsync(client, role.Id));
        Assert.Empty(await RoleAudits(db, role.Id).ToArrayAsync());
    }

    [Fact]
    public async Task Invalidates_the_limited_users_cached_permissions_before_the_ttl_expires()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var added = await PermissionAsync(db, ReadUsers);
        using var limited = await ClientAsync(app, Limited);
        using var admin = await ClientAsync(app);
        var cached = (await limited.GetFromJsonAsync<EffectivePermissions>(PermissionsPath))!;
        Assert.Contains(ReadBuildings, cached.Permissions);
        Assert.True(cached.Cache.ExpiresAt > Modified);
        var role = await ReadAsync(admin, Assert.Single(cached.Roles).Id);

        using var response = await PatchAsync(admin, role.Id, new(role.Name, role.Description, [added], role.Version));
        await ReadDetailsAsync(response);

        var next = (await limited.GetFromJsonAsync<EffectivePermissions>(PermissionsPath))!;
        Assert.DoesNotContain(ReadBuildings, next.Permissions);
        Assert.Contains(ReadUsers, next.Permissions);
    }

    [Fact]
    public async Task Denies_each_permission_and_audits_before_disclosing_role_existence()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        using var limited = await ClientAsync(app, Limited);
        var user = await db.Users.SingleAsync(row => row.Email == Limited);
        var missing = Guid.CreateVersion7();
        using var get = await limited.GetAsync($"{RolesPath}/{missing}");
        using var patch = await PatchAsync(limited, missing, new(null, null, [], 0));
        foreach (var (response, method, permission) in new[] { (get, "GET", ReadRoles), (patch, "PATCH", UpdateRoles) })
        {
            var action = permission.Split(':')[1];
            var label = await db.Permissions.Where(entry => entry.Module.Code == "ROLES_ADMINISTRATION" && entry.Action == action)
                .Select(entry => entry.Label).SingleAsync();
            await AssertErrorAsync(response, HttpStatusCode.Forbidden, "FORBIDDEN", $"No tiene permisos para {label}");
            var records = await db.Set<AuditRecord>().Where(record => record.Actor == user.Id.ToString()
                && record.Action == "ACCESS_DENIED").ToArrayAsync();
            Assert.Single(records, record =>
            {
                using var details = JsonDocument.Parse(record.AfterJson!);
                return details.RootElement.GetProperty("method").GetString() == method
                    && details.RootElement.GetProperty("permissions")[0].GetString() == permission;
            });
        }
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false, mapEndpoints: app => app.MapRoleEndpoints(),
        configureServices: services => services.AddSingleton<IUtcClock, FixedClock>());

    private async Task<HttpClient> ClientAsync(WebApplication app, string email = Admin)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<Guid> PermissionAsync(IdentityAccessDbContext db, string code) =>
        db.Permissions.Where(entry => entry.Module.Code + ":" + entry.Action == code).Select(entry => entry.Id).SingleAsync();

    private static async Task<BackofficeRole> AddRoleAsync(IdentityAccessDbContext db, string name, Guid grant,
        RoleStatus status = RoleStatus.Active, bool isProtected = false, DateTimeOffset? archivedAt = null)
    {
        var role = new BackofficeRole(name, "Descripción original", status, isProtected, Created, archivedAt: archivedAt);
        db.BackofficeRoles.Add(role);
        db.RolePermissions.Add(new RolePermission(role.Id, grant));
        await db.SaveChangesAsync();
        return role;
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid id, EditRoleRequest edit) =>
        client.PatchAsJsonAsync($"{RolesPath}/{id}", edit);

    private static async Task<RoleDetails> ReadAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"{RolesPath}/{id}");
        return await ReadDetailsAsync(response);
    }

    private static async Task<RoleDetails> ReadDetailsAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<RoleDetails>())!;
    }

    private static void AssertSameRole(RoleDetails expected, RoleDetails actual)
    {
        Assert.Equal(expected with { PermissionIds = actual.PermissionIds }, actual);
        Assert.Equal(expected.PermissionIds.Order(), actual.PermissionIds.Order());
    }

    private static async Task<ApiError> AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status,
        string code, string message)
    {
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal(code, error.Error);
        Assert.Equal(message, error.Message);
        return error;
    }

    private static IQueryable<AuditRecord> RoleAudits(IdentityAccessDbContext db, Guid id) =>
        db.Set<AuditRecord>().AsNoTracking().Where(row => row.EntityId == id.ToString());

    private sealed class FixedClock : IUtcClock
    {
        public DateTimeOffset UtcNow => Modified;
    }
}
