using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.IdentityAccess.Seed;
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
public sealed class UserListTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/users";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset DayStart = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Lists_only_backoffice_seed_accounts_and_enforces_read_permission()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        using var guest = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var unauthorized = await guest.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var active = await ReadAsync(admin);
        Assert.Equal("ACTIVE", active.Tab);
        Assert.Equal(new UserListCounters(3, 1, 0), active.Counters);
        Assert.Equal(new Pagination(1, 10, 3, 1), active.Pagination);
        Assert.Equal(new[] { Admin, Limited, "dual.role@dollarcity.com" }, active.Users.Select(row => row.Email));
        Assert.Equal(new[] { "1001", "1002", "1003" }, active.Users.Select(row => row.UserCode));
        Assert.Equal("Administrador del Sistema", Assert.Single(active.Users[0].Roles).Name);
        Assert.True(active.Users[0].HasHierarchicalProtection);
        Assert.False(active.Users[1].HasHierarchicalProtection);
        Assert.All(active.Users, row => Assert.Equal(TimeSpan.Zero, row.CreatedAt.Offset));

        var search = await ReadAsync(admin, "?searchFilter=SEGURIDAD");
        Assert.Equal(Limited, Assert.Single(search.Users).Email);
        Assert.Equal(active.Counters, search.Counters);
        Assert.Empty((await ReadAsync(admin, "?Tab=INACTIVE&searchFilter=mart%C3%ADnez")).Users);
        Assert.Equal("1004", Assert.Single((await ReadAsync(admin, "?Tab=INACTIVE&searchFilter=irene")).Users).UserCode);

        using var limited = await ClientAsync(app, Limited);
        using var denied = await limited.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("FORBIDDEN", (await denied.Content.ReadFromJsonAsync<ApiError>())!.Error);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var actor = await db.Users.Where(user => user.Email == Limited).Select(user => user.Id).SingleAsync();
        Assert.Equal(1, await db.Set<AuditRecord>().CountAsync(record => record.Actor == actor.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
        output.WriteLine("GET users: 200; active 3, inactive 1, archived 0; search SEGURIDAD: 1; anonymous 401; limited 403 and 1 audit record.");
    }

    [Fact]
    public async Task Includes_configured_archived_seed_account_in_the_archived_tab()
    {
        const string email = "archived-seed@example.test";
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var seed = new IdentitySeed([], [
            new SeedUser(email, "Archived", "Seed", null, UserOrigin.External, UserStatus.Archived,
                ["Supervisor de accesos"])
        ]);
        await seed.ApplyAsync(services.GetRequiredService<IdentityAccessDbContext>(),
            services.GetRequiredService<IBusinessCodeGenerator>(), services.GetRequiredService<IAuditWriter>(),
            services.GetRequiredService<IUtcClock>());

        using var client = await ClientAsync(app, Admin);
        var archived = await ReadAsync(client, "?Tab=ARCHIVED");
        Assert.Equal(new UserListCounters(3, 1, 1), archived.Counters);
        var user = Assert.Single(archived.Users);
        Assert.Equal(email, user.Email);
        Assert.Equal("INACTIVE", user.Status);
        Assert.Equal(user.CreatedAt, user.ArchivedAt);
    }

    [Fact]
    public async Task Filters_sorts_and_pages_on_the_server_including_archived_users()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();

        var auditor = new BackofficeRole("Auditor [Legacy]", "", RoleStatus.Inactive, false, DayStart, archivedAt: DayStart);
        var supervisor = new BackofficeRole("Supervisor Z", "", RoleStatus.Active, false, DayStart);
        db.BackofficeRoles.AddRange(auditor, supervisor);
        var first = AddUser(db, supervisor, 0, "a_b@example.test", DayStart);
        first.AssignRole(auditor);
        AddUser(db, supervisor, 1, "axb@example.test", DayStart.AddDays(1).AddTicks(-1));
        for (var index = 2; index < 30; index++)
            AddUser(db, supervisor, index, $"fixture{index}@example.test", DayStart.AddDays(1).AddSeconds(index - 2));
        var archived = AddUser(db, auditor, 30, "archived@example.test", DayStart,
            status: UserStatus.Archived, archivedAt: DayStart);
        await db.SaveChangesAsync();

        var page = await ReadAsync(client, "?PageSize=25&Page=2");
        Assert.Equal(new Pagination(2, 25, 33, 2), page.Pagination);
        Assert.Equal(8, page.Users.Length);
        Assert.Empty((await ReadAsync(client, "?Page=999")).Users);
        Assert.Equal(new UserListCounters(33, 1, 1), page.Counters);
        Assert.Equal(first.Id, Assert.Single((await ReadAsync(client, "?emailFilter=a_b")).Users).Id);
        Assert.Equal(first.Id, Assert.Single((await ReadAsync(client, "?roleFilter=%5BLegacy%5D")).Users).Id);
        Assert.Empty((await ReadAsync(client, "?roleFilter=%5BLegacy%5D&emailFilter=axb")).Users);
        Assert.Equal(first.Id, Assert.Single((await ReadAsync(client, "?searchFilter=FIXTURE&userCodeFilter=2000")).Users).Id);
        Assert.Equal(new[] { "Auditor [Legacy]", "Supervisor Z" },
            (await ReadAsync(client, "?SortBy=roles")).Users[1].Roles.Select(role => role.Name));

        var dated = await ReadAsync(client, "?createdFromFilter=2026-12-10&createdToFilter=2026-12-10", "-6");
        Assert.Equal(new[] { "a_b@example.test", "axb@example.test" }, dated.Users.Select(row => row.Email));
        var exact = await ReadAsync(client, "?updatedFromFilter=2026-12-10T00:00:00&updatedToFilter=2026-12-10T00:00:00", "-6");
        Assert.Equal(first.Id, Assert.Single(exact.Users).Id);
        var asc = await ReadAsync(client, "?SortBy=createdAt&SortOrder=ASC&PageSize=50");
        var desc = await ReadAsync(client, "?SortBy=createdAt&SortOrder=DESC&PageSize=50");
        Assert.Equal(asc.Users.Reverse().Select(row => row.Id), desc.Users.Select(row => row.Id));
        foreach (var sort in new[] { "name", "email", "department", "status", "updatedAt", "userCode" })
            Assert.Equal(10, (await ReadAsync(client, $"?SortBy={sort}")).Users.Length);

        var archivedRow = Assert.Single((await ReadAsync(client, "?Tab=ARCHIVED")).Users);
        Assert.Equal(archived.Id, archivedRow.Id);
        Assert.Equal("INACTIVE", archivedRow.Status);
        Assert.Equal(DayStart, archivedRow.ArchivedAt);
        Assert.Empty((await ReadAsync(client, "?Tab=INACTIVE&searchFilter=archived")).Users);
        Assert.Empty((await ReadAsync(client, "?Tab=ACTIVE&searchFilter=archived")).Users);

        await AssertInvalidAsync(client, "?PageSize=20", "pageSize", "pageSize must be one of: 10, 25, 50.");
        await AssertInvalidAsync(client, "?SortBy=unknown", "sortBy");
        await AssertInvalidAsync(client, "?createdFromFilter=2026-12-11&createdToFilter=2026-12-10", "createdFromFilter");
        output.WriteLine("GET users page 2 size 25: 200, 8/33 users; local date inclusivity, literal LIKE filters, sort and archived response verified.");
    }

    [Fact]
    public async Task Serves_a_filtered_sorted_page_from_ten_thousand_users_in_under_two_seconds()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var role = await db.BackofficeRoles.FirstAsync();
        foreach (var batch in Enumerable.Range(0, 10_000).Chunk(1000))
        {
            foreach (var index in batch)
                AddUser(db, role, index, $"perf-{index}@example.test", DayStart.AddSeconds(index));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await ReadAsync(client, "?emailFilter=warmup&SortBy=createdAt&SortOrder=desc");

        var start = Stopwatch.GetTimestamp();
        var result = await ReadAsync(client, "?emailFilter=perf-&SortBy=createdAt&SortOrder=desc");
        var elapsed = Stopwatch.GetElapsedTime(start);
        output.WriteLine($"GET users, 10,000 matches: HTTP 200 in {elapsed.TotalMilliseconds:F1} ms.");
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"List took {elapsed.TotalMilliseconds:F1} ms.");
        Assert.Equal(new Pagination(1, 10, 10_000, 1000), result.Pagination);
        Assert.Equal(10, result.Users.Length);
        Assert.Equal("perf-9999@example.test", result.Users[0].Email);
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false, mapEndpoints: app => app.MapUserEndpoints());

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static User AddUser(IdentityAccessDbContext db, BackofficeRole role, int index, string email,
        DateTimeOffset created, UserStatus status = UserStatus.Active, DateTimeOffset? archivedAt = null)
    {
        var user = new User(email, "Fixture", $"User {index}", "Fixture", UserOrigin.External,
            status, $"{index + 2000}", created, archivedAt: archivedAt);
        user.AssignRole(role);
        db.Users.Add(user);
        return user;
    }

    private static async Task<UserListResult> ReadAsync(HttpClient client, string query = "", string? offset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path + query);
        if (offset is not null)
            request.Headers.Add("x-offset", offset);
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<UserListResult>())!;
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
}
