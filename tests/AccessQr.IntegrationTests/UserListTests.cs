using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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
    private const string ExportPath = Path + "/export";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset DayStart = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
    private static readonly string[] ExportHeader =
    [
        "ID", "Empleado", "Correo electrónico", "Área", "Rol", "Estado",
        "Fecha y hora de creación", "Fecha y hora de Modificación"
    ];

    [Fact]
    public async Task Exports_seed_with_local_dates_and_audits_authorized_and_denied_requests()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        using var limited = await ClientAsync(app, Limited);
        using var denied = await limited.GetAsync(ExportPath + "?Tab=ACTIVE");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("FORBIDDEN", (await denied.Content.ReadFromJsonAsync<ApiError>())!.Error);

        var users = (await ReadAsync(admin)).Users;
        var before = DateTimeOffset.UtcNow.AddHours(-6);
        using var request = new HttpRequestMessage(HttpMethod.Get, ExportPath + "?Tab=ACTIVE");
        request.Headers.Add("x-offset", "-6");
        request.Headers.Add("Origin", "http://localhost:5173");
        using var response = await admin.SendAsync(request);
        var after = DateTimeOffset.UtcNow.AddHours(-6);
        var (fileName, rows) = await CsvExportAssert.ReadAsync(response, "Usuarios_Activos", ExportHeader);
        Assert.Contains("Content-Disposition", response.Headers.GetValues("Access-Control-Expose-Headers"));
        Assert.Equal(new[] { "Sara Martínez", "Bruno López", "Daniela Romero" }, rows.Select(row => row[1]));
        Assert.Equal(new[] { Admin, Limited, "dual.role@dollarcity.com" }, rows.Select(row => row[2]));
        Assert.Equal(users.Select(user => new[]
        {
            user.UserCode, $"{user.FirstName} {user.LastName}", user.Email, user.Department ?? "",
            string.Join("; ", user.Roles.Select(role => role.Name)), "Activo",
            ExportDate(user.CreatedAt), ExportDate(user.UpdatedAt)
        }), rows);
        var stamp = DateTime.ParseExact(fileName["Usuarios_Activos_".Length..^4], "yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture);
        Assert.InRange(stamp, before.DateTime.AddSeconds(-1), after.DateTime);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var limitedId = await db.Users.Where(user => user.Email == Limited).Select(user => user.Id).SingleAsync();
        Assert.Equal(1, await db.Set<AuditRecord>().CountAsync(record => record.Actor == limitedId.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(ExportPath)));
        var audit = await db.Set<AuditRecord>().SingleAsync(record => record.Action == "USUARIOS_CSV_EXPORT");
        Assert.NotEqual(AuditChange.SystemActor, audit.Actor);
        Assert.False(string.IsNullOrEmpty(audit.IpAddress));
        using var details = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal("Activos", details.RootElement.GetProperty("tab").GetString());
        Assert.Equal("ACTIVE", details.RootElement.GetProperty("parameters").GetProperty("Tab")[0].GetString());
        Assert.Equal(3, details.RootElement.GetProperty("rowCount").GetInt32());

        output.WriteLine($"GET {request.RequestUri!.PathAndQuery} (x-offset: -6) -> HTTP {(int)response.StatusCode}");
        output.WriteLine($"Content-Type: {response.Content.Headers.ContentType}");
        output.WriteLine($"Content-Disposition: {response.Content.Headers.ContentDisposition}");
        output.WriteLine("Access-Control-Expose-Headers: Content-Disposition");
        output.WriteLine($"UTF-8 BOM: {Convert.ToHexString((await response.Content.ReadAsByteArrayAsync()).AsSpan(0, 3))}");
        output.WriteLine(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Exports_all_matching_rows_in_list_order_and_escapes_only_csv_cells()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var roles = await db.BackofficeRoles.OrderByDescending(role => role.Name).Take(2).ToArrayAsync();
        string[] departments = ["=cmd|'/c calc'!A1", "-Ventas", "Ventas"];
        for (var index = 0; index < 30; index++)
        {
            var user = new User($"export-{index}@example.test", "Export", $"User {index}",
                index < departments.Length ? departments[index] : "Fixture", UserOrigin.External,
                UserStatus.Active, $"{index + 2000}", DayStart.AddMinutes(index));
            foreach (var role in roles)
                user.AssignRole(role);
            db.Users.Add(user);
        }
        await db.SaveChangesAsync();

        const string sort = "?Tab=ACTIVE&SortBy=createdAt&SortOrder=DESC";
        var listed = new List<UserListItem>();
        for (var page = 1; page <= 4; page++)
            listed.AddRange((await ReadAsync(admin, $"{sort}&PageSize=10&Page={page}")).Users);
        using var response = await admin.GetAsync(ExportPath + sort + "&PageSize=10&Page=1");
        var (_, rows) = await CsvExportAssert.ReadAsync(response, "Usuarios_Activos", ExportHeader);
        Assert.Equal(33, rows.Length);
        Assert.Equal(listed.Select(user => user.Email), rows.Select(row => row[2]));
        for (var index = 0; index < departments.Length; index++)
        {
            var email = $"export-{index}@example.test";
            var user = listed.Single(user => user.Email == email);
            var row = rows.Single(row => row[2] == email);
            Assert.Equal(departments[index], user.Department);
            Assert.Equal(CsvExportAssert.Escaped(departments[index]), row[3]);
            Assert.Equal(string.Join("; ", roles.Reverse().Select(role => role.Name)), row[4]);
        }

        var filters = sort + "&searchFilter=export&departmentFilter=Ventas&createdFromFilter=2026-12-10"
            + $"&roleFilter={Uri.EscapeDataString(roles[0].Name)}";
        using var filtered = await admin.GetAsync(ExportPath + filters + "&Page=0&PageSize=7");
        var (_, filteredRows) = await CsvExportAssert.ReadAsync(filtered, "Usuarios_Activos", ExportHeader);
        Assert.Equal(new[] { "export-2@example.test", "export-1@example.test" }, filteredRows.Select(row => row[2]));
    }

    [Fact]
    public async Task Exports_only_headers_for_an_empty_tab_and_applies_the_shared_row_ceiling()
    {
        await using var app = await StartAsync(new() { ["Export:MaxRows"] = "2" });
        using var admin = await ClientAsync(app, Admin);
        using var empty = await admin.GetAsync(ExportPath + "?Tab=ARCHIVED");
        Assert.Empty((await CsvExportAssert.ReadAsync(empty, "Usuarios_Archivados", ExportHeader)).Rows);
        using var inactive = await admin.GetAsync(ExportPath + "?Tab=INACTIVE");
        var row = Assert.Single((await CsvExportAssert.ReadAsync(inactive, "Usuarios_Inactivos", ExportHeader)).Rows);
        Assert.Equal("Inactivo", row[5]);

        using var oversized = await admin.GetAsync(ExportPath + "?Tab=ACTIVE");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, oversized.StatusCode);
        var error = (await oversized.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("EXPORT_TOO_LARGE", error.Error);
        Assert.Equal("La exportación supera el máximo de registros permitido. Aplique más filtros e intente de nuevo.",
            error.Message);
    }

    private static string ExportDate(DateTimeOffset utc) =>
        utc.ToOffset(TimeSpan.FromHours(-6)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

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

    private Task<WebApplication> StartAsync(Dictionary<string, string?>? settings = null)
    {
        settings ??= [];
        settings["Auth:Authority"] = fixtures.Keycloak.Authority;
        return BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings, useTestServer: false,
            mapEndpoints: app => app.MapUserEndpoints());
    }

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
