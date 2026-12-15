using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BackofficePermissionTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string CreateUser = "USERS_ADMINISTRATION:CREATE";
    private const string ReadUsers = "USERS_ADMINISTRATION:READ";
    private const string ReadBuildings = "CATALOGS:READ_BUILDINGS";
    private const string CreateRoute = "/api/v1/test/users";
    private const string AnyRoute = "/api/v1/test/any";
    private const string OverrideRoute = "/api/v1/test/buildings";
    private const string DenialMessage = "No tiene permisos para realizar esta acción.";

    [Fact]
    public async Task Authorizes_before_binding_and_audits_the_limited_caller_but_not_the_sysadmin()
    {
        var handled = 0;
        await using var app = await StartAsync(endpoints =>
            endpoints.MapPost(CreateRoute, (CreateUserRequest request) =>
            {
                Interlocked.Increment(ref handled);
                return TypedResults.Ok(request);
            }).RequireBackofficePermission(CreateUser));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var limited = await db.Users.SingleAsync(user => user.Email == "bo.limited@dollarcity.com");
        var admin = await db.Users.SingleAsync(user => user.Email == "sysadmin@dollarcity.com");
        var label = await db.Permissions.Where(permission =>
                permission.Module.Code == "USERS_ADMINISTRATION" && permission.Action == "CREATE")
            .Select(permission => permission.Label).SingleAsync();
        var requestedAt = DateTimeOffset.UtcNow;

        using var denied = await SendAsync(client, HttpMethod.Post, CreateRoute, limited.Email, "{");
        await AssertDeniedAsync(denied, $"No tiene permisos para {label}");
        output.WriteLine($"{limited.Email}: {(int)denied.StatusCode} {await denied.Content.ReadAsStringAsync()}");
        Assert.Equal(0, Volatile.Read(ref handled));
        var record = await AssertAuditAsync(db, limited.Id, "POST", CreateRoute, CreateUser);
        Assert.InRange(record.OccurredAtUtc, requestedAt, DateTimeOffset.UtcNow);

        using var allowed = await SendAsync(client, HttpMethod.Post, CreateRoute, admin.Email, """{"name":"Example"}""");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        output.WriteLine($"{admin.Email}: {(int)allowed.StatusCode} {await allowed.Content.ReadAsStringAsync()}");
        Assert.Equal(1, Volatile.Read(ref handled));
        Assert.False(await db.Set<AuditRecord>().AnyAsync(audit =>
            audit.Actor == admin.Id.ToString() && audit.Action == "ACCESS_DENIED"));

        using var anonymous = await client.PostAsync(CreateRoute, new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("TOKEN_MISSING", (await anonymous.Content.ReadFromJsonAsync<ApiError>())!.Error);
    }

    [Fact]
    public async Task Uses_catalog_prerequisites_account_state_any_of_and_message_overrides()
    {
        await using var app = await StartAsync(endpoints =>
        {
            endpoints.MapPost(CreateRoute, () => TypedResults.Ok()).RequireBackofficePermission(CreateUser);
            endpoints.MapGet(AnyRoute, () => TypedResults.Ok()).RequireBackofficePermission([ReadBuildings, ReadUsers]);
            endpoints.MapGet(OverrideRoute, () => TypedResults.Ok())
                .RequireBackofficePermission(ReadBuildings, DenialMessage);
        });
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var custom = new BackofficeRole("U02.2 test role", "", RoleStatus.Active, false);
        var tester = await db.Users.SingleAsync(user => user.Email == "no.role@dollarcity.com");
        var inactive = await db.Users.SingleAsync(user => user.Email == "inactive.user@dollarcity.com");
        var limited = await db.Users.SingleAsync(user => user.Email == "bo.limited@dollarcity.com");
        tester.AssignRole(custom);
        db.BackofficeRoles.Add(custom);
        var catalog = await db.Permissions.Include(permission => permission.Module)
            .ToDictionaryAsync(permission => $"{permission.Module.Code}:{permission.Action}");
        var create = catalog[CreateUser];
        var read = catalog[ReadUsers];
        var buildings = catalog[ReadBuildings];
        db.RolePermissions.Add(new RolePermission(custom.Id, create.Id));
        await db.SaveChangesAsync();

        using var withoutBase = await SendAsync(client, HttpMethod.Post, CreateRoute, tester.Email);
        await AssertDeniedAsync(withoutBase, $"No tiene permisos para {create.Label}");
        await AssertAuditAsync(db, tester.Id, "POST", CreateRoute, CreateUser);

        using var neither = await SendAsync(client, HttpMethod.Get, AnyRoute, tester.Email);
        await AssertDeniedAsync(neither, $"No tiene permisos para {buildings.Label}");
        await AssertAuditAsync(db, tester.Id, "GET", AnyRoute, ReadBuildings, ReadUsers);

        using var overridden = await SendAsync(client, HttpMethod.Get, OverrideRoute, inactive.Email);
        await AssertDeniedAsync(overridden, DenialMessage);
        await AssertAuditAsync(db, inactive.Id, "GET", OverrideRoute, ReadBuildings);

        db.RolePermissions.Add(new RolePermission(custom.Id, read.Id));
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<PermissionCacheEviction>()
            .EvictAsync(new PermissionChange.User(tester.Id));
        using var secondGrant = await SendAsync(client, HttpMethod.Get, AnyRoute, tester.Email);
        Assert.Equal(HttpStatusCode.OK, secondGrant.StatusCode);
        await AssertAuditAsync(db, tester.Id, "GET", AnyRoute, ReadBuildings, ReadUsers);

        using var active = await SendAsync(client, HttpMethod.Get, OverrideRoute, limited.Email);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        await db.Users.Where(user => user.Id == limited.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.Status, UserStatus.Archived));
        using var archived = await SendAsync(client, HttpMethod.Get, OverrideRoute, limited.Email);
        await AssertDeniedAsync(archived, DenialMessage);
        await AssertAuditAsync(db, limited.Id, "GET", OverrideRoute, ReadBuildings);
    }

    [Fact]
    public async Task Denies_and_audits_a_backoffice_request_from_the_building_admin()
    {
        await using var app = await StartAsync(endpoints =>
            endpoints.MapGet(OverrideRoute, () => TypedResults.Ok())
                .RequireBackofficePermission(ReadBuildings, DenialMessage));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var buildingAdmin = await db.Users.SingleAsync(user => user.Email == "building.admin@dollarcity.com");

        using var response = await SendAsync(client, HttpMethod.Get, OverrideRoute, buildingAdmin.Email);
        await AssertDeniedAsync(response, DenialMessage);
        var audit = await AssertAuditAsync(db, buildingAdmin.Id, "GET", OverrideRoute, ReadBuildings);
        output.WriteLine($"{buildingAdmin.Email}: GET {OverrideRoute} {(int)response.StatusCode}, audit: {audit.Action}");
    }

    private Task<WebApplication> StartAsync(Action<WebApplication> mapEndpoints) =>
        BackendHost.StartAsync(fixtures.NewDatabase(), settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = fixtures.Keycloak.Authority
        }, useTestServer: false, mapEndpoints: mapEndpoints);

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string email, string? body = null)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task AssertDeniedAsync(HttpResponseMessage response, string message)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal("FORBIDDEN", error!.Error);
        Assert.Null(error.Field);
        Assert.Equal(message, error.Message);
    }

    private static async Task<AuditRecord> AssertAuditAsync(IdentityAccessDbContext db, Guid userId, string method,
        string route, params string[] permissions)
    {
        var records = await db.Set<AuditRecord>().AsNoTracking().Where(record =>
            record.Actor == userId.ToString() && record.Action == "ACCESS_DENIED").ToListAsync();
        var record = Assert.Single(records, candidate =>
            JsonSerializer.Deserialize<DenialAudit>(candidate.AfterJson!, JsonSerializerOptions.Web)!.Route == route);
        var details = JsonSerializer.Deserialize<DenialAudit>(record.AfterJson!, JsonSerializerOptions.Web)!;
        Assert.Equal("BackOffice", details.Platform);
        Assert.Equal(method, details.Method);
        Assert.Equal(permissions, details.Permissions);
        Assert.Equal(TimeSpan.Zero, record.OccurredAtUtc.Offset);
        Assert.Equal(IPAddress.Loopback, IPAddress.Parse(record.IpAddress!));
        return record;
    }

    public sealed record CreateUserRequest(string Name);
    private sealed record DenialAudit(string Platform, string Method, string Route, string[] Permissions);
}
