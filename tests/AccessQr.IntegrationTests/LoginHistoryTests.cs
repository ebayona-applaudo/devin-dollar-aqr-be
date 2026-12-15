using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AccessQr.Api.History;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.Audit.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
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
public sealed class LoginHistoryTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/login-history";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Lists_successful_sign_ins_from_both_platforms_newest_first_with_resolved_users()
    {
        var codes = new CountingWebAppUserCodeProvider();
        await using var app = await StartAsync(codes);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var admin = await identity.Users.SingleAsync(user => user.Email == Admin);
        var dual = await identity.Users.SingleAsync(user => user.Email == "dual.role@dollarcity.com");
        var tenant = await identity.Users.SingleAsync(user => user.Email == "tenant.admin@example.com");
        codes.Add(dual.Id, "ANF-004");
        codes.Add(dual.Id, "DC-002");
        codes.Add(dual.Id, "DC-001");
        var deletedUserId = Guid.CreateVersion7();

        for (var index = 0; index < 22; index++)
            audit.LoginRecords.Add(Record(admin.Id, admin.Email, ["administrador del sistema"],
                LoginPlatforms.BackOffice, Start.AddMinutes(index)));
        var tieA = Record(dual.Id, dual.Email, ["SUPERVISOR DE ACCESOS"], LoginPlatforms.BackOffice,
            Start.AddHours(1));
        var tieB = Record(dual.Id, dual.Email, ["anfitrión dollarcity", "Rol retirado"], LoginPlatforms.WebApp,
            Start.AddHours(1));
        audit.LoginRecords.AddRange(tieA, tieB,
            Record(tenant.Id, tenant.Email, ["Administrador de inquilino"], LoginPlatforms.WebApp,
                Start.AddMinutes(50)),
            Record(deletedUserId, "deleted@dollarcity.com", ["Supervisor de accesos"], LoginPlatforms.BackOffice,
                Start.AddMinutes(40), "unknown"),
            Record(admin.Id, admin.Email, [], LoginPlatforms.BackOffice, Start.AddHours(2),
                result: "Credenciales inválidas"),
            Record(admin.Id, admin.Email, [], LoginPlatforms.BackOffice, Start.AddHours(2), result: "Sin permisos"));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);

        var first = await ReadAsync(client);
        Assert.Equal(new Pagination(1, 10, 26, 3), first.Pagination);
        Assert.Equal(10, first.Items.Length);
        Assert.Equal(first.Items.Select(item => item.LoggedInAt).OrderDescending(),
            first.Items.Select(item => item.LoggedInAt));
        var expectedTie = new[] { tieA.Id, tieB.Id }.Order().ToArray();
        Assert.Equal(expectedTie, first.Items.Take(2).Select(item => item.Id));
        Assert.All(first.Items, item => Assert.Equal(TimeSpan.Zero, item.LoggedInAt.Offset));
        Assert.Equal(1, codes.Calls);
        Assert.Equal([dual.Id, tenant.Id], codes.LastUserIds.Order());

        var backOffice = first.Items.Single(item => item.Id == tieA.Id);
        Assert.Equal(((Guid?)dual.Id, dual.BusinessCode, "Daniela Romero", dual.Email, "BACKOFFICE", Start.AddHours(1),
                "203.0.113.7"),
            (backOffice.UserId, (string?)backOffice.UserCode, backOffice.UserName, backOffice.Email,
                backOffice.Platform, backOffice.LoggedInAt, backOffice.IpAddress));
        Assert.Equal(["Supervisor de accesos"], backOffice.Roles);
        var webApp = first.Items.Single(item => item.Id == tieB.Id);
        Assert.Equal(("DC-001", "Daniela Romero", "WEBAPP"), (webApp.UserCode, webApp.UserName, webApp.Platform));
        Assert.Equal(["Anfitrión Dollarcity", "Rol retirado"], webApp.Roles);
        var noCode = first.Items.Single(item => item.UserId == tenant.Id);
        Assert.Equal((string.Empty, "Teresa Aguilar", tenant.Email), (noCode.UserCode, noCode.UserName, noCode.Email));
        var deleted = first.Items.Single(item => item.UserId == deletedUserId);
        Assert.Equal((string.Empty, string.Empty, "deleted@dollarcity.com", "unknown"),
            (deleted.UserCode, deleted.UserName, deleted.Email, deleted.IpAddress));
        Assert.Equal(["Administrador del Sistema"], first.Items.First(item => item.UserId == admin.Id).Roles);

        var ids = new HashSet<Guid>();
        for (var page = 1; page <= 3; page++)
            foreach (var item in (await ReadAsync(client, $"?page={page}")).Items)
                Assert.True(ids.Add(item.Id));
        Assert.Equal(26, ids.Count);
        Assert.Equal(6, (await ReadAsync(client, "?page=3")).Items.Length);
        var beyond = await ReadAsync(client, "?page=9");
        Assert.Equal(new Pagination(9, 10, 26, 3), beyond.Pagination);
        Assert.Empty(beyond.Items);
        Assert.Equal(25, (await ReadAsync(client, "?pageSize=25")).Items.Length);
        var ascending = await ReadAsync(client, "?SortBy=loggedInAt&SortOrder=asc&PageSize=50");
        Assert.Equal(Start, ascending.Items[0].LoggedInAt);
        Assert.Equal(ascending.Items.Select(item => item.LoggedInAt).Order(),
            ascending.Items.Select(item => item.LoggedInAt));
        Assert.Equal(ascending.Items.Select(item => item.Id),
            (await ReadAsync(client, "?sortOrder=asc&pageSize=50")).Items.Select(item => item.Id));
        Assert.Equal(first.Items.Select(item => item.Id),
            (await ReadAsync(client, "?sortBy=loggedInAt")).Items.Select(item => item.Id));

        await AssertInvalidAsync(client, "?pageSize=20", "pageSize", "pageSize must be one of: 10, 25, 50.");
        await AssertInvalidAsync(client, "?page=0", "page", "page must be 1 or more.");
        await AssertInvalidAsync(client, "?sortBy=email", "sortBy");
        await AssertInvalidAsync(client, "?sortOrder=sideways", "sortOrder");
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            foreach (var route in new[] { Path, $"{Path}/{tieA.Id}" })
            {
                using var mutation = await client.SendAsync(new HttpRequestMessage(method, route));
                Assert.Contains(mutation.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
            }
        }
        output.WriteLine($"GET {Path} -> {first.Pagination}; first row {webApp.UserCode} {webApp.Platform} {string.Join("|", webApp.Roles)}");
    }

    [Fact]
    public async Task Denies_without_the_login_history_permission_before_validating_parameters()
    {
        await using var app = await StartAsync(new CountingWebAppUserCodeProvider());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var limited = await db.Users.Include(user => user.Roles).SingleAsync(user => user.Email == Limited);
        var roleId = Assert.Single(limited.Roles).RoleId;
        using var client = await ClientAsync(app, Limited);
        Assert.Empty((await ReadAsync(client)).Items);

        var grant = await db.RolePermissions.SingleAsync(link => link.RoleId == roleId
            && link.Permission.Module.Code == "HISTORY" && link.Permission.Action == "READ_LOGIN_HISTORY");
        db.RolePermissions.Remove(grant);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<PermissionCacheEviction>()
            .EvictAsync(new PermissionChange.Role(roleId));

        using var denied = await client.GetAsync($"{Path}?pageSize=20&sortBy=email");
        await AssertDeniedAsync(denied, "No tiene permiso para ver el historial de inicios de sesión.");
        using var english = new HttpRequestMessage(HttpMethod.Get, Path);
        english.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
        using var englishDenied = await client.SendAsync(english);
        await AssertDeniedAsync(englishDenied, "You do not have permission to view the sign-in history.");
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limited.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
        output.WriteLine($"Without HISTORY:READ_LOGIN_HISTORY: GET {Path}?pageSize=20 -> {(int)denied.StatusCode} {await denied.Content.ReadAsStringAsync()}");
    }

    private Task<WebApplication> StartAsync(CountingWebAppUserCodeProvider codes) =>
        BackendHost.StartAsync(fixtures.NewDatabase(),
            settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
            useTestServer: false, mapEndpoints: app => app.MapLoginHistoryEndpoints(),
            configureServices: services => services.AddSingleton<IWebAppUserCodeProvider>(codes));

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static LoginRecord Record(Guid userId, string email, string[] roles, string platform,
        DateTimeOffset at, string ip = "203.0.113.7", string result = LoginResults.Success) =>
        new(new LoginRecordEntry($"sid-{Guid.CreateVersion7():N}", "client", userId, email, roles, platform,
            AuthenticationMethods.SsoAd, string.Empty, at, ip, result));

    private static async Task<LoginHistoryResult> ReadAsync(HttpClient client, string query = "")
    {
        using var response = await client.GetAsync(Path + query);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<LoginHistoryResult>())!;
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

    private static async Task AssertDeniedAsync(HttpResponseMessage response, string message)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("FORBIDDEN", error.Error);
        Assert.Equal(message, error.Message);
    }

    private sealed class CountingWebAppUserCodeProvider : IWebAppUserCodeProvider
    {
        private readonly List<UserCodedAssignment> _assignments = [];

        public int Calls { get; private set; }
        public IReadOnlyCollection<Guid> LastUserIds { get; private set; } = [];

        public void Add(Guid userId, string code) => _assignments.Add(new UserCodedAssignment(userId, code));

        public Task<IReadOnlyList<UserCodedAssignment>> GetCodesAsync(
            IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastUserIds = userIds.ToArray();
            return Task.FromResult<IReadOnlyList<UserCodedAssignment>>(
                _assignments.Where(assignment => userIds.Contains(assignment.UserId)).ToArray());
        }
    }
}
