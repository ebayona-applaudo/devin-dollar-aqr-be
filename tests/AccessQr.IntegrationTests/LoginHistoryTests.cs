using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api.History;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.Audit.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class LoginHistoryTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/login-history";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private const string ExportPath = Path + "/export";
    private const string ExportAction = "LOGIN_HISTORY_CSV_EXPORT";
    private const string ExportName = "HistorialInicioSesion";
    private static readonly string[] CsvHeader =
        ["Usuario (Código)", "Usuario (Nombre)", "Roles", "Plataforma", "Última sesión", "IP de origen"];
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Exports_all_matching_successes_in_list_order_with_local_time_and_one_audit_record()
    {
        await using var app = await StartAsync(new CountingWebAppUserCodeProvider());
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var admin = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>()
            .Users.SingleAsync(user => user.Email == Admin);
        for (var i = 0; i < 34; i++)
            audit.LoginRecords.Add(Record(admin.Id, admin.Email, ["Supervisor", "Auditor"],
                i < 23 ? LoginPlatforms.BackOffice : LoginPlatforms.WebApp, Start.AddMinutes(i / 2)));
        audit.LoginRecords.AddRange(
            Record(Guid.CreateVersion7(), "gone@dollarcity.com", ["=cmd|'/c calc'!A1"],
                LoginPlatforms.BackOffice, Start, "+1"),
            Record(admin.Id, admin.Email, [], LoginPlatforms.BackOffice, Start, result: "Credenciales inválidas"),
            Record(admin.Id, admin.Email, [], LoginPlatforms.BackOffice, Start, result: "Cuenta bloqueada"));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);
        client.DefaultRequestHeaders.Add("x-offset", "-6");
        client.DefaultRequestHeaders.Add("Origin", "http://localhost:5173");
        const string query = "?Platforms=BACKOFFICE&SortBy=loggedInAt&SortOrder=asc";
        var before = DateTimeOffset.UtcNow;
        using var response = await client.GetAsync(ExportPath + query + "&Page=2&PageSize=10&ignored=1");
        var after = DateTimeOffset.UtcNow;
        var (fileName, rows) = await CsvExportAssert.ReadAsync(response, ExportName, CsvHeader);
        Assert.Equal(fileName, response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Contains("Content-Disposition", Assert.Single(response.Headers.GetValues("Access-Control-Expose-Headers")),
            StringComparison.OrdinalIgnoreCase);
        var stamp = DateTime.ParseExact(fileName[(ExportName.Length + 1)..^4], "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        Assert.InRange(stamp, before.AddHours(-6).DateTime.AddSeconds(-1), after.AddHours(-6).DateTime);

        var expected = new List<LoginHistoryItem>();
        for (var page = 1; page <= 3; page++)
            expected.AddRange((await ReadAsync(client, $"{query}&page={page}")).Items);
        Assert.Equal(24, rows.Length);
        Assert.Equal(expected.Select(row => new[]
        {
            string.IsNullOrEmpty(row.UserCode) ? row.Email : row.UserCode, row.UserName,
            CsvExportAssert.Escaped(string.Join("; ", row.Roles)), "BackOffice",
            row.LoggedInAt.ToOffset(TimeSpan.FromHours(-6)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            CsvExportAssert.Escaped(row.IpAddress)
        }), rows);
        Assert.Contains(rows, row => row[2] == "Supervisor; Auditor");
        Assert.Equal(["gone@dollarcity.com", "", "'=cmd|'/c calc'!A1", "BackOffice", "2026-12-10 08:00:00", "'+1"],
            rows.Single(row => row[0] == "gone@dollarcity.com"));

        var entry = await audit.Set<AuditRecord>().AsNoTracking().SingleAsync(record => record.Action == ExportAction);
        Assert.Equal(new JsonWebToken(client.DefaultRequestHeaders.Authorization!.Parameter!).Subject, entry.Actor);
        Assert.Equal(TimeSpan.Zero, entry.OccurredAtUtc.Offset);
        Assert.InRange(entry.OccurredAtUtc, before, after);
        Assert.False(string.IsNullOrWhiteSpace(entry.IpAddress));
        using var details = JsonDocument.Parse(entry.AfterJson!);
        Assert.Equal("SUCCESS", details.RootElement.GetProperty("result").GetString());
        Assert.Equal(24, details.RootElement.GetProperty("rowCount").GetInt32());
        var parameters = details.RootElement.GetProperty("parameters");
        Assert.Equal("BACKOFFICE", parameters.GetProperty("Platforms")[0].GetString());
        Assert.Equal("loggedInAt", parameters.GetProperty("SortBy")[0].GetString());
        Assert.Equal("asc", parameters.GetProperty("SortOrder")[0].GetString());
        Assert.False(parameters.TryGetProperty("Page", out _));
        Assert.False(parameters.TryGetProperty("PageSize", out _));
        Assert.False(parameters.TryGetProperty("ignored", out _));
        output.WriteLine($"GET {ExportPath}{query}&Page=2&PageSize=10 -> {(int)response.StatusCode} {fileName}; BOM, {rows.Length} rows. First row: {string.Join(",", rows[0])}");
        output.WriteLine($"Audit {entry.Action}: {entry.AfterJson}");

        foreach (var sort in new[] { "user", "roles", "ip" })
        {
            var sortedQuery = $"?SortBy={sort}&SortOrder=asc&PageSize=50";
            var listed = (await ReadAsync(client, sortedQuery)).Items;
            using var sortedResponse = await client.GetAsync(ExportPath + sortedQuery + "&Page=ignored");
            var (_, sortedRows) = await CsvExportAssert.ReadAsync(sortedResponse, ExportName, CsvHeader);
            Assert.Equal(listed.Select(row => (row.UserCode == "" ? row.Email : row.UserCode,
                LoginHistoryPlatforms.FromCode(row.Platform), CsvExportAssert.Escaped(row.IpAddress))),
                sortedRows.Select(row => (row[0], row[3], row[5])));
        }
    }

    [Fact]
    public async Task Exports_the_stored_platform_label_for_a_custom_platform()
    {
        const string platform = "Custom client";
        await using var app = await StartAsync(new CountingWebAppUserCodeProvider());
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        audit.LoginRecords.Add(Record(Guid.CreateVersion7(), "custom@dollarcity.com", [], platform, Start));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);

        Assert.Equal(platform, Assert.Single((await ReadAsync(client)).Items).Platform);
        using var response = await client.GetAsync(ExportPath);
        var (_, rows) = await CsvExportAssert.ReadAsync(response, ExportName, CsvHeader);
        Assert.Equal(platform, Assert.Single(rows)[3]);
    }

    [Fact]
    public async Task Exports_only_headers_for_empty_results_and_audits_rejected_exports()
    {
        await using var app = await StartAsync(new CountingWebAppUserCodeProvider(), new() { ["Export:MaxRows"] = "20" });
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var id = Guid.CreateVersion7();
        audit.LoginRecords.AddRange(Enumerable.Range(0, 35).Select(i =>
            Record(id, "gone@dollarcity.com", [], LoginPlatforms.BackOffice, Start.AddMinutes(i))));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);

        using var empty = await client.GetAsync(ExportPath + "?Ip=nomatch");
        Assert.Empty((await CsvExportAssert.ReadAsync(empty, ExportName, CsvHeader)).Rows);
        using var oversized = await client.GetAsync(ExportPath);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, oversized.StatusCode);
        var error = (await oversized.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("EXPORT_TOO_LARGE", error.Error);
        Assert.Equal("El resultado excede el máximo permitido para exportación. Aplique más filtros.", error.Message);
        using var invalid = await client.GetAsync(ExportPath + "?Platforms=other");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("platforms", (await invalid.Content.ReadFromJsonAsync<ApiError>())!.Field);

        var entries = await audit.Set<AuditRecord>().Where(record => record.Action == ExportAction).ToArrayAsync();
        Assert.Equal(3, entries.Length);
        Assert.Equal(["ERROR", "SUCCESS", "TOO_LARGE"], entries.Select(entry =>
        {
            using var details = JsonDocument.Parse(entry.AfterJson!);
            Assert.Equal(0, details.RootElement.GetProperty("rowCount").GetInt32());
            return details.RootElement.GetProperty("result").GetString();
        }).Order());
    }

    [Fact]
    public async Task Audits_a_timed_out_export_before_returning_the_shared_error()
    {
        var codes = new CountingWebAppUserCodeProvider { Delay = TimeSpan.FromSeconds(10) };
        await using var app = await StartAsync(codes, new() { ["Export:TimeoutSeconds"] = "1" });
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var tenant = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>()
            .Users.SingleAsync(user => user.Email == "tenant.admin@example.com");
        audit.LoginRecords.Add(Record(tenant.Id, tenant.Email, [], LoginPlatforms.WebApp, Start));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);

        using var response = await client.GetAsync(ExportPath + "?User=Teresa");
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("EXPORT_TIMEOUT", error.Error);
        Assert.Equal("La exportación tardó demasiado. Aplique más filtros e intente de nuevo.", error.Message);
        var entry = await audit.Set<AuditRecord>().SingleAsync(record => record.Action == ExportAction);
        using var details = JsonDocument.Parse(entry.AfterJson!);
        Assert.Equal("TIMEOUT", details.RootElement.GetProperty("result").GetString());
        Assert.Equal(0, details.RootElement.GetProperty("rowCount").GetInt32());
    }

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
    public async Task Filters_sorts_and_suggests_from_successful_sign_ins()
    {
        var codes = new CountingWebAppUserCodeProvider();
        await using var app = await StartAsync(codes);
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var dual = await identity.Users.SingleAsync(user => user.Email == "dual.role@dollarcity.com");
        var building = await identity.Users.SingleAsync(user => user.Email == "building.admin@dollarcity.com");
        var tenant = await identity.Users.SingleAsync(user => user.Email == "tenant.admin@example.com");
        codes.Add(dual.Id, "DC-001");
        codes.Add(building.Id, "ADM-1000");
        codes.Add(tenant.Id, "ADM-999");
        var adminRole = Record(building.Id, building.Email, ["Administrador de edificio"], LoginPlatforms.WebApp,
            Start.AddHours(-10.5), "203.0.113.8");
        var auditor = Record(tenant.Id, tenant.Email, ["Supervisor", "Auditor"], LoginPlatforms.WebApp, Start);
        var host = Record(dual.Id, dual.Email, ["Bodega"], LoginPlatforms.WebApp, Start);
        var approver = Record(dual.Id, dual.Email, ["Supervisor", "Aprobador", "Anfitrión Dollarcity"], LoginPlatforms.BackOffice, Start);
        var gone = Record(Guid.CreateVersion7(), "gone@dollarcity.com", ["% Rol", "Supervisor"], LoginPlatforms.BackOffice, Start, "x[y");
        var underscore = Record(Guid.CreateVersion7(), "relative@dollarcity.com", ["_Rol"], LoginPlatforms.BackOffice, Start);
        audit.LoginRecords.AddRange(adminRole, auditor, host, approver, gone, underscore);
        audit.LoginRecords.AddRange(Enumerable.Range(0, 22).Select(_ =>
            Record(gone.UserId!.Value, gone.Email, ["Supervisor"], LoginPlatforms.BackOffice, Start)));
        await audit.SaveChangesAsync();
        using var client = await ClientAsync(app, Admin);

        async Task AssertIds(string query, params LoginRecord[] expected)
        {
            using var response = await client.GetAsync(Path + query);
            var body = await response.Content.ReadAsStringAsync();
            output.WriteLine($"GET {Path}{query} -> {(int)response.StatusCode} {body}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = (await response.Content.ReadFromJsonAsync<LoginHistoryResult>())!;
            Assert.Equal(expected.Select(record => record.Id), result.Items.Select(item => item.Id));
        }

        await AssertIds("?Platforms=WEBAPP&SortBy=user&SortOrder=asc", auditor, adminRole, host);
        await AssertIds("?Platforms=WEBAPP&SortBy=roles&SortOrder=asc", adminRole, auditor, host);
        await AssertIds("?Role=ADMINISTRADOR", adminRole);
        await AssertIds("?Role=anfitrion", approver);
        await AssertIds("?Role=aprob", approver);
        await AssertIds("?Role=%25", gone);
        await AssertIds("?Role=_", underscore);
        await AssertIds("?Ip=%5B", gone);
        await AssertIds("?User=dc-00", host);
        await AssertIds("?User=gone%40&Ip=%5B", gone);
        await AssertIds($"?UserIds={host.UserId}&UserIds={auditor.UserId}&Platforms=WEBAPP&SortBy=user", auditor, host);
        await AssertIds("?Platforms=WEBAPP&SortBy=ip&SortOrder=desc&Ip=203.0.113.8", adminRole);
        await AssertIds("?LoggedInFrom=2026-12-09&LoggedInTo=2026-12-09");
        client.DefaultRequestHeaders.Add("x-offset", "-6");
        await AssertIds("?LoggedInFrom=2026-12-09&LoggedInTo=2026-12-09", adminRole);
        client.DefaultRequestHeaders.Remove("x-offset");
        await AssertInvalidAsync(client, "?Platforms=OTHER", "platforms");
        await AssertInvalidAsync(client, "?LoggedInFrom=2026-12-10&LoggedInTo=2026-12-01", "loggedInFrom");
        await AssertInvalidAsync(client, "?UserIds=bad-id", "userIds");
        await AssertInvalidAsync(client, "/user-options?query=d", "query");

        var options = await client.GetFromJsonAsync<LoginHistoryUserOption[]>($"{Path}/user-options?query=dc-00");
        Assert.Equal(new LoginHistoryUserOption(dual.Id, "DC-001", "Daniela Romero", dual.Email), Assert.Single(options!));
        Assert.Equal(dual.Id, Assert.Single((await client.GetFromJsonAsync<LoginHistoryUserOption[]>(
            $"{Path}/user-options?userIds={dual.Id}"))!).UserId);
        var roles = (await client.GetFromJsonAsync<string[]>($"{Path}/role-options"))!;
        Assert.Equal(roles.Order(StringComparer.OrdinalIgnoreCase), roles);
        Assert.Contains("Administrador del Sistema", roles);
        Assert.All(new[] { "Administrador de edificio", "Administrador de inquilino", "Anfitrión",
            "Anfitrión Dollarcity", "Aprobador" }, role => Assert.Contains(role, roles));

        var ids = new HashSet<Guid>();
        for (var index = 1; index <= 3; index++)
        {
            var page = await ReadAsync(client, $"?Platforms=BACKOFFICE&Role=supervisor&page={index}");
            Assert.Equal(24, page.Pagination.TotalRecords);
            Assert.All(page.Items, item => Assert.True(ids.Add(item.Id)));
        }
        Assert.Equal(24, ids.Count);
    }

    [Fact]
    public async Task Reads_first_page_with_role_filter_and_user_sort_for_ten_thousand_records()
    {
        var codes = new CountingWebAppUserCodeProvider();
        await using var app = await StartAsync(codes);
        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var admin = await identity.Users.SingleAsync(user => user.Email == Admin);
        for (var batch = 0; batch < 10; batch++)
        {
            audit.LoginRecords.AddRange(Enumerable.Range(0, 1000).Select(index => Record(
                batch == 0 ? admin.Id : Guid.CreateVersion7(), batch == 0 ? admin.Email : $"historic-{batch}-{index}@example.com",
                index % 2 == 0 ? ["Administrador de edificio"] : ["Supervisor"], LoginPlatforms.BackOffice, Start)));
            await audit.SaveChangesAsync();
            audit.ChangeTracker.Clear();
        }
        using var client = await ClientAsync(app, Admin);
        _ = await ReadAsync(client);

        const string query = "?Role=admin&SortBy=user";
        var timer = Stopwatch.StartNew();
        using var response = await client.GetAsync(Path + query);
        var body = await response.Content.ReadAsStringAsync();
        timer.Stop();
        output.WriteLine($"10,000 records: GET {Path}{query} -> {(int)response.StatusCode} in {timer.ElapsedMilliseconds} ms\n{body}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<LoginHistoryResult>())!;
        Assert.Equal(5000, result.Pagination.TotalRecords);
        Assert.Equal(10, result.Items.Length);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"First page took {timer.ElapsedMilliseconds} ms.");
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
        foreach (var endpoint in new[] { "/user-options?query=a", "/role-options", "/export?sortBy=email" })
        {
            using var deniedOptions = await client.GetAsync(Path + endpoint);
            await AssertDeniedAsync(deniedOptions, "No tiene permiso para ver el historial de inicios de sesión.");
        }
        using var english = new HttpRequestMessage(HttpMethod.Get, Path);
        english.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
        using var englishDenied = await client.SendAsync(english);
        await AssertDeniedAsync(englishDenied, "You do not have permission to view the sign-in history.");
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limited.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == limited.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(ExportPath)));
        Assert.False(await db.Set<AuditRecord>().AnyAsync(record => record.Action == ExportAction));
        output.WriteLine($"Without HISTORY:READ_LOGIN_HISTORY: GET {Path}?pageSize=20 -> {(int)denied.StatusCode} {await denied.Content.ReadAsStringAsync()}");
    }

    private Task<WebApplication> StartAsync(CountingWebAppUserCodeProvider codes, Dictionary<string, string?>? settings = null)
    {
        settings ??= new();
        settings["Auth:Authority"] = fixtures.Keycloak.Authority;
        return BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings,
            useTestServer: false, mapEndpoints: app => app.MapLoginHistoryEndpoints(),
            configureServices: services => services.AddOptionLists().AddSingleton<IWebAppUserCodeProvider>(codes));
    }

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

        public TimeSpan Delay { get; init; }
        public int Calls { get; private set; }
        public IReadOnlyCollection<Guid> LastUserIds { get; private set; } = [];

        public void Add(Guid userId, string code) => _assignments.Add(new UserCodedAssignment(userId, code));

        public async Task<IReadOnlyList<UserCodedAssignment>> GetCodesAsync(
            IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastUserIds = userIds.ToArray();
            if (Delay > TimeSpan.Zero)
                await Task.Delay(Delay, cancellationToken);
            return _assignments.Where(assignment => userIds.Contains(assignment.UserId)).ToArray();
        }
    }
}
