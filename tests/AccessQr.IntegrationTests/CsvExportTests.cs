using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class CsvExportTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = ExportSampleEndpoints.Path;
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset Created = new(2026, 12, 10, 3, 30, 0, TimeSpan.Zero);
    private static readonly string[] Header = ["Nombre", "Estado", "Fecha de creación"];

    [Fact]
    public async Task Exports_every_row_of_the_current_tab_filters_and_sort_with_escaping_and_audit()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var values = CsvExportAssert.FormulaInjectionValues.Append(CsvExportAssert.SafeValue)
            .Concat(Enumerable.Range(0, 12).Select(index => $"Fila {index:D2}")).ToArray();
        db.ExportSamples.AddRange(values.Select((name, index) => new ExportSample
        {
            Name = $"{name} U28.3", CreatedAt = Created.AddMinutes(index)
        }));
        db.ExportSamples.Add(new ExportSample { Name = "Inactiva U28.3", Active = false, CreatedAt = Created });
        db.ExportSamples.Add(new ExportSample { Name = "Fuera del filtro", CreatedAt = Created });
        await db.SaveChangesAsync();

        const string query = "?tab=ACTIVE&name=U28.3&sortBy=name&sortOrder=desc&page=2&pageSize=10";
        var list = await client.GetFromJsonAsync<ExportSampleList>(Path + query);
        var before = DateTimeOffset.UtcNow.AddHours(-6);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}/export{query}");
        request.Headers.Add("x-offset", "-6");
        using var response = await client.SendAsync(request);
        var after = DateTimeOffset.UtcNow.AddHours(-6);
        var (fileName, rows) = await CsvExportAssert.ReadAsync(response, "Muestras_Activos", Header);

        Assert.Equal(list!.Pagination.TotalRecords, rows.Length);
        Assert.Equal(values.Length, rows.Length);
        var listed = new List<ExportSample>();
        for (var page = 1; page <= list.Pagination.TotalPages; page++)
            listed.AddRange((await client.GetFromJsonAsync<ExportSampleList>(
                $"{Path}?tab=ACTIVE&name=U28.3&sortBy=name&sortOrder=desc&page={page}&pageSize=10"))!.Items);
        Assert.Equal(listed.Select(row => new[]
        {
            CsvExportAssert.Escaped(row.Name), "Activo",
            row.CreatedAt.ToOffset(TimeSpan.FromHours(-6)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        }), rows);
        Assert.Contains(rows, row => row[0] == "'=SUM(A1:A2) U28.3");
        Assert.Contains(rows, row => row[0] == "Torre 1 U28.3");
        Assert.Equal("2026-12-09 21:30:00", rows.Single(row => row[0] == "'=SUM(A1:A2) U28.3")[2]);
        var stamp = DateTime.ParseExact(fileName["Muestras_Activos_".Length..^4], "yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture);
        Assert.InRange(stamp, before.DateTime.AddSeconds(-1), after.DateTime);

        var json = await client.GetStringAsync(Path + "?name=SUM(A1");
        Assert.Contains("\"=SUM(A1:A2) U28.3\"", json);

        var audit = await db.Set<AuditRecord>().AsNoTracking()
            .SingleAsync(record => record.Action == "MUESTRAS_CSV_EXPORT");
        Assert.Equal("CsvExport", audit.EntityType);
        Assert.Equal("Muestras", audit.EntityId);
        Assert.False(string.IsNullOrEmpty(audit.IpAddress));
        Assert.NotEqual(AuditChange.SystemActor, audit.Actor);
        using var details = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal("Activos", details.RootElement.GetProperty("tab").GetString());
        Assert.Equal(values.Length, details.RootElement.GetProperty("rowCount").GetInt32());
        var parameters = details.RootElement.GetProperty("parameters");
        Assert.Equal("U28.3", parameters.GetProperty("name")[0].GetString());
        Assert.Equal("desc", parameters.GetProperty("sortOrder")[0].GetString());
        Assert.False(parameters.TryGetProperty("page", out _));
        Assert.False(parameters.TryGetProperty("pageSize", out _));
        output.WriteLine($"GET {Path}/export{query} -> {(int)response.StatusCode} {fileName}, {rows.Length} rows " +
            $"(list total {list.Pagination.TotalRecords}); first row: {string.Join(",", rows[0])}");
        output.WriteLine($"audit {audit.Action} actor={audit.Actor} ip={audit.IpAddress} {audit.AfterJson}");
    }

    [Fact]
    public async Task Rejects_an_export_above_the_row_ceiling_before_writing_it()
    {
        await using var app = await StartAsync(new() { ["Export:MaxRows"] = "3" });
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        db.ExportSamples.AddRange(Enumerable.Range(0, 4).Select(index =>
            new ExportSample { Name = $"Fila {index}", CreatedAt = Created }));
        await db.SaveChangesAsync();

        using var allowed = await client.GetAsync($"{Path}/export?name=Fila%201");
        Assert.Single((await CsvExportAssert.ReadAsync(allowed, "Muestras_Activos", Header)).Rows);
        using var response = await client.GetAsync($"{Path}/export");

        await AssertErrorAsync(response, HttpStatusCode.UnprocessableEntity, "EXPORT_TOO_LARGE",
            "La exportación supera el máximo de registros permitido. Aplique más filtros e intente de nuevo.");
        Assert.Equal(1, await db.Set<AuditRecord>().CountAsync(record => record.Action == "MUESTRAS_CSV_EXPORT"));
    }

    [Fact]
    public async Task Stops_an_export_that_exceeds_the_timeout()
    {
        await using var app = await StartAsync(new() { ["Export:TimeoutSeconds"] = "1" });
        using var client = await ClientAsync(app, Admin);

        var started = DateTimeOffset.UtcNow;
        using var response = await client.GetAsync($"{Path}/export?name={ExportSampleEndpoints.SlowName}");

        await AssertErrorAsync(response, HttpStatusCode.GatewayTimeout, "EXPORT_TIMEOUT",
            "La exportación tardó demasiado. Aplique más filtros e intente de nuevo.");
        Assert.InRange(DateTimeOffset.UtcNow - started, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Requires_the_list_permission_and_valid_list_parameters()
    {
        await using var app = await StartAsync();
        using var limited = await ClientAsync(app, Limited);
        using var admin = await ClientAsync(app, Admin);

        using var denied = await limited.GetAsync($"{Path}/export");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var invalid = await admin.GetAsync($"{Path}/export?sortBy=unknown");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("sortBy", (await invalid.Content.ReadFromJsonAsync<ApiError>())!.Field);
        using var ignoredPaging = await admin.GetAsync($"{Path}/export?page=0&pageSize=7");
        Assert.Empty((await CsvExportAssert.ReadAsync(ignoredPaging, "Muestras_Activos", Header)).Rows);
        using var inactive = await admin.GetAsync($"{Path}/export?tab=INACTIVE");
        Assert.Empty((await CsvExportAssert.ReadAsync(inactive, "Muestras_Inactivos", Header)).Rows);
    }

    [Fact]
    public async Task Cors_exposes_the_download_file_name_to_the_local_apps()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}/export");
        request.Headers.Add("Origin", "http://localhost:5173");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Content-Disposition",
            Assert.Single(response.Headers.GetValues("Access-Control-Expose-Headers")));
        output.WriteLine($"GET {Path}/export Origin=http://localhost:5173 -> Access-Control-Expose-Headers: " +
            $"Content-Disposition; Content-Disposition: {response.Content.Headers.ContentDisposition}");
    }

    private async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        string message)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal(code, error!.Error);
        Assert.Equal(message, error.Message);
        output.WriteLine($"{response.RequestMessage!.RequestUri!.PathAndQuery} -> {(int)status} {code}: {message}");
    }

    private Task<WebApplication> StartAsync(Dictionary<string, string?>? settings = null)
    {
        settings ??= [];
        settings["Auth:Authority"] = fixtures.Keycloak.Authority;
        return BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings, useTestServer: false,
            mapEndpoints: app => app.MapExportSampleEndpoints());
    }

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
