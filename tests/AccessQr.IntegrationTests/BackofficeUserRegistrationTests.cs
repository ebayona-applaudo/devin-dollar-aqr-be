using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api.Users;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BackofficeUserRegistrationTests(BackendFixtures fixtures)
{
    private const string Users = "/api/v1/users";
    private const string Search = "/api/v1/internal-users/search";
    private const string Catalog = "/api/v1/roles/catalog";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private const string NewEmployee = "nuevo.empleado@dollarcity.com";
    private const string DuplicateMessage = "Este correo ya está registrado por lo que el usuario no puede ser creado.";

    [Fact]
    public async Task Search_validates_filters_and_reports_directory_outages_without_storing_a_user()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var directory = app.Services.GetRequiredService<FakeCorporateDirectory>();
        var role = await ActiveRoleAsync(app);

        var found = await client.GetFromJsonAsync<SearchResponse>(Search + "?search=%20romero%20");
        Assert.Equal(1, found!.Total);
        Assert.Equal(new SearchEmployee("00000000-0000-4000-8000-000000000007", "Daniela Romero",
            "dual.role@dollarcity.com", "Daniela", "Romero", "Operaciones de Edificios"), Assert.Single(found.Results));
        var excluded = await client.GetFromJsonAsync<SearchResponse>(Search
            + "?search=romero&excludeIds=other,%20" + found.Results[0].UserId);
        Assert.Equal(0, excluded!.Total);
        Assert.Empty(excluded.Results);
        var disabled = await client.GetFromJsonAsync<SearchResponse>(Search + "?search=ad.disabled");
        Assert.Empty(disabled!.Results);

        directory.MakeUnavailable(DirectoryUnavailableReason.Unreachable);
        await AssertErrorAsync(await client.GetAsync(Search + "?search=%20a%20"), HttpStatusCode.BadRequest, "QUERY_TOO_SHORT");
        await AssertErrorAsync(await client.GetAsync(Search + "?search=romero"), HttpStatusCode.ServiceUnavailable,
            "DIRECTORY_UNAVAILABLE");
        await AssertErrorAsync(await PostAsync(client, NewEmployee, role.Id), HttpStatusCode.BadGateway, "AD_SERVICE_UNAVAILABLE");
        directory.MakeUnavailable(DirectoryUnavailableReason.Timeout);
        await AssertErrorAsync(await PostAsync(client, NewEmployee, role.Id), HttpStatusCode.GatewayTimeout, "AD_TIMEOUT");

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        Assert.False(await db.Users.AnyAsync(user => user.Email == NewEmployee));
        Assert.False(await db.Set<AuditRecord>().AnyAsync(record => record.Action == "Crear usuario"));
    }

    [Fact]
    public async Task Creates_from_directory_with_next_code_roles_and_audit_but_no_email()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var role = await ActiveRoleAsync(app);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var precedingCode = await db.Database.SqlQueryRaw<long>("""
            SELECT CONVERT(bigint, last_used_value) AS [Value] FROM sys.sequences
            WHERE name = 'BackofficeUser'
            """).SingleAsync();
        Assert.False(await db.Users.AnyAsync(user => user.Email == NewEmployee));

        using var response = await client.PostAsJsonAsync(Users, new
        {
            email = NewEmployee.ToUpperInvariant(),
            roleIds = new[] { role.Id, role.Id },
            firstName = "Falso",
            lastName = "Falso",
            department = "Falso",
            status = "INACTIVE"
        });
        var item = await ReadCreatedAsync(response);
        Assert.Equal(7, item.Id.Version);
        Assert.Equal(BusinessCodeGenerator.Format(BusinessCodeKind.BackofficeUser, precedingCode + 1), item.UserCode);
        Assert.Equal(NewEmployee, item.Email);
        Assert.Equal("Lucía", item.FirstName);
        Assert.Equal("Castillo", item.LastName);
        Assert.Equal("Compras", item.Department);
        Assert.Equal("ACTIVE", item.Status);
        Assert.Null(item.ArchivedAt);
        Assert.Equal(TimeSpan.Zero, item.CreatedAt.Offset);
        Assert.Equal(item.CreatedAt, item.UpdatedAt);
        Assert.Equal(role, Assert.Single(item.Roles));
        Assert.True(item.HasHierarchicalProtection);

        var list = await client.GetFromJsonAsync<UserListResult>(Users + "?emailFilter=" + NewEmployee);
        var listed = Assert.Single(list!.Users);
        Assert.Equal(item with { Roles = listed.Roles }, listed);
        Assert.Equal(item.Roles, listed.Roles);
        Assert.Equal(UserOrigin.Dollarcity, (await db.Users.SingleAsync(user => user.Id == item.Id)).Origin);
        var actorId = await db.Users.Where(user => user.Email == Admin).Select(user => user.Id).SingleAsync();
        var audit = await db.Set<AuditRecord>().SingleAsync(entry => entry.EntityId == item.Id.ToString());
        Assert.Equal("Crear usuario", audit.Action);
        Assert.Equal(actorId.ToString(), audit.Actor);
        Assert.Equal(TimeSpan.Zero, audit.OccurredAtUtc.Offset);
        Assert.False(string.IsNullOrWhiteSpace(audit.IpAddress));
        Assert.False(string.IsNullOrWhiteSpace(audit.CorrelationId));
        using var after = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal(NewEmployee, after.RootElement.GetProperty("email").GetString());
        Assert.Equal(role.Id, after.RootElement.GetProperty("roles")[0].GetProperty("id").GetGuid());
        Assert.Equal(role.Name, after.RootElement.GetProperty("roles")[0].GetProperty("name").GetString());

        Assert.False(await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications.AnyAsync());
        using var mailpit = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var mail = await mailpit.GetFromJsonAsync<JsonElement>("/api/v1/search?query=to:" + Uri.EscapeDataString(NewEmployee));
        var messages = mail.GetProperty("messages");
        Assert.True(messages.ValueKind == JsonValueKind.Null || messages.GetArrayLength() == 0);
    }

    [Fact]
    public async Task Promotes_existing_account_and_evicts_stale_permissions()
    {
        const string email = "no.role@dollarcity.com";
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var role = await ActiveRoleAsync(app);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var before = await db.Users.AsNoTracking().SingleAsync(user => user.Email == email);
        Assert.Null(before.BusinessCode);
        var permissions = scope.ServiceProvider.GetRequiredService<GetEffectivePermissions>();
        Assert.Empty((await permissions.HandleAsync("existing-account", email, default)).Roles);

        using var response = await PostAsync(client, email.ToUpperInvariant(), role.Id);
        var item = await ReadCreatedAsync(response);
        Assert.Equal(before.Id, item.Id);
        Assert.Equal(before.CreatedAt, item.CreatedAt);
        Assert.Equal("Nicolás", item.FirstName);
        Assert.Equal("Ortiz", item.LastName);
        Assert.Equal("Finanzas", item.Department);
        Assert.Equal("ACTIVE", item.Status);
        Assert.False(string.IsNullOrEmpty(item.UserCode));
        Assert.Equal(role, Assert.Single(item.Roles));
        var account = await db.Users.Include(user => user.Roles).SingleAsync(user => user.Email == email);
        Assert.Equal(role.Id, Assert.Single(account.Roles).RoleId);
        Assert.Equal(role.Id, Assert.Single((await permissions.HandleAsync("existing-account", email, default)).Roles).Id);
    }

    [Fact]
    public async Task Rejects_invalid_requests_in_order_and_existing_backoffice_users_in_any_state()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var role = await ActiveRoleAsync(app);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var inactive = new BackofficeRole("Rol inactivo U09.3", "", RoleStatus.Inactive, false, DateTimeOffset.UnixEpoch);
        var archived = new BackofficeRole("Rol archivado U09.3", "", RoleStatus.Active, false, DateTimeOffset.UnixEpoch,
            archivedAt: DateTimeOffset.UnixEpoch);
        db.BackofficeRoles.AddRange(inactive, archived);
        await db.SaveChangesAsync();

        await AssertErrorAsync(await PostAsync(client, "abc@"), HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "El correo ingresado no es válido.", "email");
        await AssertErrorAsync(await client.PostAsJsonAsync(Users, new { email = NewEmployee }), HttpStatusCode.BadRequest,
            "VALIDATION_ERROR", "Seleccione al menos un rol.", "roleIds");
        await AssertErrorAsync(await PostAsync(client, NewEmployee), HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "Seleccione al menos un rol.", "roleIds");
        foreach (var invalidRole in new[] { inactive.Id, archived.Id, Guid.Empty })
            await AssertErrorAsync(await PostAsync(client, "nobody@dollarcity.com", role.Id, invalidRole),
                HttpStatusCode.NotFound, "ROLE_NOT_FOUND_OR_INACTIVE", "Uno de los roles seleccionados ya no está disponible.");
        foreach (var email in new[] { "nobody@dollarcity.com", "ad.disabled@dollarcity.com", "external.approver@camco.com.sv" })
            await AssertErrorAsync(await PostAsync(client, email, role.Id), HttpStatusCode.NotFound, "AD_EMPLOYEE_NOT_FOUND");

        var retired = new User(NewEmployee, "", "", null, UserOrigin.Dollarcity, UserStatus.Archived,
            createdAt: DateTimeOffset.UnixEpoch, archivedAt: DateTimeOffset.UnixEpoch);
        retired.AssignRole(role: await db.BackofficeRoles.FindAsync(role.Id) ?? throw new InvalidOperationException());
        db.Users.Add(retired);
        await db.SaveChangesAsync();
        foreach (var duplicate in new[] { Admin, "INACTIVE.USER@DOLLARCITY.COM", NewEmployee })
            await AssertErrorAsync(await PostAsync(client, duplicate, role.Id), HttpStatusCode.Conflict,
                "EMAIL_ALREADY_EXISTS", DuplicateMessage);

        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        await AssertErrorAsync(await PostAsync(client, ""), HttpStatusCode.BadRequest, "VALIDATION_ERROR",
            "The email address is invalid.", "email");
    }

    [Fact]
    public async Task Concurrent_registrations_have_one_winner_and_one_audit()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        var role = await ActiveRoleAsync(app);

        var responses = await Task.WhenAll(PostAsync(client, NewEmployee, role.Id),
            PostAsync(client, NewEmployee.ToUpperInvariant(), role.Id));
        using var winner = Assert.Single(responses, result => result.StatusCode == HttpStatusCode.Created);
        await AssertErrorAsync(Assert.Single(responses, result => result.StatusCode != HttpStatusCode.Created),
            HttpStatusCode.Conflict, "EMAIL_ALREADY_EXISTS", DuplicateMessage);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await db.Users.SingleAsync(row => row.Email == NewEmployee);
        Assert.Equal(user.Id, (await ReadCreatedAsync(winner)).Id);
        Assert.Single(await db.Set<AuditRecord>().Where(entry => entry.Action == "Crear usuario").ToListAsync());
    }

    [Fact]
    public async Task Routes_require_permission_and_catalog_returns_only_active_non_archived_roles_in_order()
    {
        await using var app = await StartAsync();
        using var limited = await ClientAsync(app, Limited);
        using var admin = await ClientAsync(app, Admin);
        await AssertErrorAsync(await PostAsync(limited, "abc@"), HttpStatusCode.Forbidden, "FORBIDDEN");
        await AssertErrorAsync(await limited.GetAsync(Search + "?search=a"), HttpStatusCode.Forbidden, "FORBIDDEN");
        await AssertErrorAsync(await limited.GetAsync(Catalog), HttpStatusCode.Forbidden, "FORBIDDEN");

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var limitedId = await db.Users.Where(user => user.Email == Limited).Select(user => user.Id).SingleAsync();
        var denials = await db.Set<AuditRecord>()
            .Where(entry => entry.Action == "ACCESS_DENIED" && entry.EntityId == limitedId.ToString()).ToListAsync();
        Assert.Equal(3, denials.Count);
        var deniedRoutes = denials.Select(entry => JsonSerializer.Deserialize<Denial>(entry.AfterJson!)!.route);
        Assert.Equal(new[] { Search, Catalog, Users }, deniedRoutes.Order(StringComparer.Ordinal));

        var original = (await admin.GetFromJsonAsync<RoleCatalog>(Catalog))!.Roles;
        var last = new BackofficeRole("ZZZZ U09.3", "", RoleStatus.Active, false, DateTimeOffset.UnixEpoch);
        var first = new BackofficeRole("AAAA U09.3", "", RoleStatus.Active, false, DateTimeOffset.UnixEpoch);
        db.BackofficeRoles.AddRange(last, first,
            new BackofficeRole("BB Inactivo", "", RoleStatus.Inactive, false, DateTimeOffset.UnixEpoch),
            new BackofficeRole("CC Archivado", "", RoleStatus.Active, false, DateTimeOffset.UnixEpoch,
                archivedAt: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var catalog = (await admin.GetFromJsonAsync<RoleCatalog>(Catalog))!.Roles;
        Assert.Equal(new PermissionRole(first.Id, first.Name), catalog[0]);
        Assert.Equal(original, catalog[1..^1]);
        Assert.Equal(new PermissionRole(last.Id, last.Name), catalog[^1]);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData(2, 2)]
    public async Task Directory_search_limits_each_authorized_user_to_configured_requests_per_minute(int? configured, int expected)
    {
        await using var app = await StartAsync(configured);
        using var admin = await ClientAsync(app, Admin);
        using var other = await ClientAsync(app, Limited);
        var role = await ActiveRoleAsync(app);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            var user = await db.Users.Include(item => item.Roles).SingleAsync(item => item.Email == Limited);
            user.AssignRole((await db.BackofficeRoles.FindAsync(role.Id))!);
            await db.SaveChangesAsync();
        }
        for (var i = 0; i < expected; i++)
        {
            using var ok = await admin.GetAsync(Search + "?search=romero");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        var limited = await admin.GetAsync(Search + "?search=romero");
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        await AssertErrorAsync(limited, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        using var independent = await other.GetAsync(Search + "?search=romero");
        Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
    }

    private Task<WebApplication> StartAsync(int? rateLimit = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Auth:Authority"] = fixtures.Keycloak.Authority,
            ["Smtp:Host"] = fixtures.Keycloak.MailpitHost,
            ["Smtp:Port"] = fixtures.Keycloak.MailpitSmtpPort.ToString(CultureInfo.InvariantCulture),
            ["Smtp:Security"] = "None",
            ["Smtp:SenderAddress"] = "accessqr@example.test"
        };
        if (rateLimit is { } configured)
            settings["Directory:SearchRateLimitPerMinute"] = configured.ToString(CultureInfo.InvariantCulture);
        return BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings, useTestServer: false,
            mapEndpoints: app => app.MapUserEndpoints().MapRoleEndpoints().MapBackofficeUserEndpoints(),
            configureServices: services =>
            {
                services.AddSingleton(services =>
                {
                    var options = services.GetRequiredService<IOptions<DirectoryOptions>>().Value;
                    var seed = DirectorySeed.Load(DirectorySeed.ResolvePath(options.SeedPath), options);
                    var extra = DirectorySeed.Load(Path.Combine(BackendFixtures.RepositoryRoot(),
                        "tests", "AccessQr.IntegrationTests", "u09-3-directory-users.json"), options);
                    return new FakeCorporateDirectory([.. seed, .. extra]);
                });
            });
    }

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<UserListRole> ActiveRoleAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().BackofficeRoles
            .Where(role => role.Name == "Administrador del Sistema")
            .Select(role => new UserListRole(role.Id, role.Name))
            .SingleAsync();
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string email, params Guid[] roleIds) =>
        client.PostAsJsonAsync(Users, new { email, roleIds });

    private static async Task<UserListItem> ReadCreatedAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<UserListItem>())!;
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        string? message = null, string? field = null)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"Expected {status}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
            Assert.Equal(code, error.Error);
            if (message is not null)
                Assert.Equal(message, error.Message);
            if (field is not null)
                Assert.Equal(field, error.Field);
        }
    }

    private sealed record SearchResponse(SearchEmployee[] Results, int Total);
    private sealed record SearchEmployee(string UserId, string Name, string Email, string FirstName, string LastName,
        string? Department);
    private sealed record RoleCatalog(PermissionRole[] Roles);
    private sealed record Denial(string route);
}
