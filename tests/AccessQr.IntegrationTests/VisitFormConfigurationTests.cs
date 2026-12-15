using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AccessQr.Api;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class VisitFormConfigurationTests(BackendFixtures fixtures)
{
    private const string Route = "/api/v1/visit-form-configuration";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private const string Updated = "VISIT_FORM_CONFIGURATION_UPDATED";

    [Fact]
    public async Task Catalogs_migrations_initialize_the_form_without_the_development_seed()
    {
        var options = new DbContextOptionsBuilder<CatalogsDbContext>();
        options.UseModuleSqlServer<CatalogsDbContext>(fixtures.NewDatabase(), CatalogsDbContext.Schema);
        await using var db = new CatalogsDbContext(options.Options);
        await db.Database.MigrateAsync();

        var form = await new GetVisitFormConfiguration(db).HandleAsync(CancellationToken.None);
        Assert.Equal(1, form.Version);
        Assert.Equal(10, form.MaxVisitorsPerRequest);
        Assert.Equal(15, form.Sections.Sum(section => section.Fields.Length));
        Assert.Equal(5, form.RejectionReasons.Length);
    }

    [Fact]
    public async Task Reads_seed_and_persists_only_real_changes_with_one_audit()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(1, seed.Version);
        Assert.Equal(10, seed.MaxVisitorsPerRequest);
        Assert.Equal(TimeSpan.Zero, seed.UpdatedAt.Offset);
        Assert.Equal(new[] { "BASIC", "VISIT_DETAILS" }, seed.Sections.Select(section => section.Section));
        Assert.Equal(new[] { "firstName", "lastName", "documentType", "documentNumber", "mobilePhone", "email",
                "company", "comment", "host", "visitReason", "validity", "usageCount", "parkingRequired",
                "specialAccessRequired", "attachments" },
            seed.Sections.SelectMany(section => section.Fields).Select(field => field.Key));
        Assert.All(seed.Sections.SelectMany(section => section.Fields), field =>
        {
            Assert.True(field.Enabled && field.Predefined);
            Assert.Equal(field.Locked, field.Required);
            Assert.Equal(7, field.Id.Version);
            Assert.Null(field.Type);
        });
        Assert.Equal(new[] { "firstName", "lastName", "host", "visitReason", "validity" },
            seed.Sections.SelectMany(section => section.Fields).Where(field => field.Locked).Select(field => field.Key));
        using var noOp = await admin.PutAsJsonAsync(Route, Request(seed));
        Assert.Equal(seed.UpdatedAt, (await ReadAsync(noOp)).UpdatedAt);
        Assert.Empty(await AuditsAsync(app, Updated));

        var start = DateTimeOffset.UtcNow;
        using var changed = await admin.PutAsJsonAsync(Route, Request(seed, "mobilePhone"));
        var saved = await ReadAsync(changed);
        Assert.Equal(2, saved.Version);
        using var anotherSession = await ClientAsync(app, Admin);
        var reread = (await anotherSession.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(saved.UpdatedAt, reread.UpdatedAt);
        Assert.False(Field(reread, "mobilePhone").Enabled);
        Assert.All(reread.Sections.SelectMany(section => section.Fields).Where(field => field.Key != "mobilePhone"),
            field => Assert.True(field.Enabled));

        await using var scope = app.Services.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var configuration = await catalog.VisitFormConfigurations.SingleAsync();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var actor = await identity.Users.SingleAsync(user => user.Email == Admin);
        var audit = Assert.Single(await AuditsAsync(app, Updated));
        Assert.Equal(actor.Id, configuration.UpdatedBy);
        Assert.Equal(actor.Id.ToString(), audit.Actor);
        Assert.Equal(configuration.Id.ToString(), audit.EntityId);
        Assert.Equal(7, configuration.Id.Version);
        Assert.InRange(audit.OccurredAtUtc, start, DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.Zero, audit.OccurredAtUtc.Offset);
        Assert.True(IPAddress.TryParse(audit.IpAddress, out _));
        AssertFlags(audit.BeforeJson!, enabled: true);
        AssertFlags(audit.AfterJson!, enabled: false);
    }

    [Fact]
    public async Task Rejects_invalid_bodies_before_version_and_permission_before_binding()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        using var limited = await ClientAsync(app, Limited);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        var fields = Request(seed).Fields!;
        using var deniedGet = await limited.GetAsync(Route);
        using var deniedPut = await limited.PutAsync(Route, new StringContent("{", Encoding.UTF8, "application/json"));
        foreach (var denied in new[] { deniedGet, deniedPut })
        {
            var error = await ErrorAsync(denied, HttpStatusCode.Forbidden, "FORBIDDEN");
            Assert.StartsWith("No tiene permisos para", error.Message);
        }
        Assert.Equal(2, (await AuditsAsync(app, "ACCESS_DENIED")).Count);

        await InvalidAsync(fields.Select(field => field!.Key == "visitReason"
            ? field with { Enabled = false } : field).ToArray(), "visitReason", "Este campo no puede deshabilitarse");
        await InvalidAsync(fields.Select(field => field!.Key == "email"
            ? field with { Enabled = false, Required = true } : field).ToArray(), "email");
        await InvalidAsync(fields[1..], "firstName");
        await InvalidAsync([.. fields, fields[0]], "firstName");
        await InvalidAsync([.. fields, new("unknown", true, false)], "fields");

        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(seed.Version, reread.Version);
        Assert.Equal(seed.UpdatedAt, reread.UpdatedAt);
        Assert.Empty(await AuditsAsync(app, Updated));

        async Task InvalidAsync(VisitFormFieldUpdate?[] changes, string field, string? message = null)
        {
            using var response = await admin.PutAsJsonAsync(Route, Request(seed) with
            {
                Version = seed.Version + 1,
                Fields = changes
            });
            var error = await ErrorAsync(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
            Assert.Equal(field, error.Field);
            if (message is not null)
                Assert.Equal(message, Assert.Single(error.Fields).Message);
        }
    }

    [Fact]
    public async Task Reads_ordered_reasons_and_saves_audits_and_filters_the_active_catalog()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(new[]
        {
            ("UNSCHEDULED_VISIT", "Visita no agendada"),
            ("INCOMPLETE_DOCUMENTATION", "Documentación incompleta"),
            ("BLACKLISTED_PERSON", "Persona en lista negra"),
            ("OUTSIDE_AUTHORIZED_HOURS", "Fuera de horario autorizado"),
            ("NO_HOST_AUTHORIZATION", "Sin autorización del anfitrión")
        }, seed.RejectionReasons.Select(reason => (reason.Code, reason.Name)));
        Assert.All(seed.RejectionReasons, reason =>
        {
            Assert.True(reason.Active);
            Assert.Equal(7, reason.Id.Version);
        });

        var target = seed.RejectionReasons[2];
        var changes = Request(seed).RejectionReasons!
            .Select(reason => reason!.Id == target.Id ? reason with { Active = false } : reason).ToArray();
        using var response = await admin.PutAsJsonAsync(Route, Request(seed) with { RejectionReasons = changes });
        var saved = await ReadAsync(response);
        Assert.Equal(seed.Version + 1, saved.Version);
        var expected = seed.RejectionReasons
            .Select(reason => reason.Id == target.Id ? reason with { Active = false } : reason).ToArray();
        Assert.Equal(expected, saved.RejectionReasons);
        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(expected, reread.RejectionReasons);

        await using var scope = app.Services.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<GetActiveRejectionReasons>();
        Assert.Equal(expected.Where(reason => reason.Active)
                .Select(reason => new ActiveRejectionReason(reason.Id, reason.Code, reason.Name)),
            await query.HandleAsync(CancellationToken.None));

        var audit = Assert.Single(await AuditsAsync(app, Updated));
        AssertReason(audit.BeforeJson!, active: true);
        AssertReason(audit.AfterJson!, active: false);

        void AssertReason(string json, bool active)
        {
            using var document = JsonDocument.Parse(json);
            var entry = Assert.Single(document.RootElement.EnumerateArray());
            Assert.Equal(target.Id, entry.GetProperty("id").GetGuid());
            Assert.Equal(target.Name, entry.GetProperty("name").GetString());
            Assert.Equal(active, entry.GetProperty("active").GetBoolean());
        }
    }

    [Fact]
    public async Task Rejects_invalid_reasons_before_version_without_saving_any_changes()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        var request = Request(seed, "mobilePhone");
        var reasons = request.RejectionReasons!;
        await InvalidAsync(request with
        {
            RejectionReasons = reasons.Select(reason => reason! with { Active = false }).ToArray()
        }, "Debe haber al menos un motivo de rechazo activo.");
        request = request with { Version = seed.Version + 1 };
        await InvalidAsync(request with { RejectionReasons = null });
        await InvalidAsync(request with { RejectionReasons = reasons[1..] });
        await InvalidAsync(request with { RejectionReasons = [.. reasons, reasons[0]] });
        await InvalidAsync(request with { RejectionReasons = [.. reasons, new(Guid.NewGuid(), false)] });
        await InvalidAsync(request with { RejectionReasons = [reasons[0]! with { Active = null }, .. reasons[1..]] });

        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(seed.Version, reread.Version);
        Assert.Equal(seed.UpdatedAt, reread.UpdatedAt);
        Assert.Equal(seed.RejectionReasons, reread.RejectionReasons);
        Assert.True(Field(reread, "mobilePhone").Enabled);
        Assert.Empty(await AuditsAsync(app, Updated));

        async Task InvalidAsync(VisitFormSaveRequest body, string? message = null)
        {
            using var response = await admin.PutAsJsonAsync(Route, body);
            var error = await ErrorAsync(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
            Assert.Equal("rejectionReasons", error.Field);
            var issue = Assert.Single(error.Fields);
            Assert.Equal("rejectionReasons", issue.Field);
            if (message is not null)
                Assert.Equal(message, issue.Message);
        }
    }

    [Fact]
    public async Task Saves_field_changes_with_an_empty_rejection_reason_catalog()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        await db.RejectionReasons.ExecuteDeleteAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Empty(seed.RejectionReasons);

        var request = Request(seed, "mobilePhone");
        using var missing = await admin.PutAsJsonAsync(Route, request with { RejectionReasons = null });
        var error = await ErrorAsync(missing, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
        Assert.Equal("rejectionReasons", error.Field);

        using var response = await admin.PutAsJsonAsync(Route, request);
        var saved = await ReadAsync(response);
        Assert.Equal(seed.Version + 1, saved.Version);
        Assert.Empty(saved.RejectionReasons);
        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.False(Field(reread, "mobilePhone").Enabled);
        Assert.Empty(reread.RejectionReasons);
        Assert.Single(await AuditsAsync(app, Updated));
    }

    [Fact]
    public async Task Saves_limits_above_ten_and_audits_old_and_new_values()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;

        using var change = await admin.PutAsJsonAsync(Route, Request(seed, maxVisitors: 25));
        var saved = await ReadAsync(change);
        Assert.Equal(25, saved.MaxVisitorsPerRequest);
        Assert.Equal(seed.Version + 1, saved.Version);
        var audit = Assert.Single(await AuditsAsync(app, Updated));
        using var before = JsonDocument.Parse(audit.BeforeJson!);
        using var after = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal(10, Assert.Single(before.RootElement.EnumerateArray()).GetProperty("maxVisitorsPerRequest").GetInt32());
        Assert.Equal(25, Assert.Single(after.RootElement.EnumerateArray()).GetProperty("maxVisitorsPerRequest").GetInt32());

        using var secondChange = await admin.PutAsJsonAsync(Route, Request(saved, maxVisitors: 50));
        Assert.Equal(50, (await ReadAsync(secondChange)).MaxVisitorsPerRequest);
        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(50, reread.MaxVisitorsPerRequest);
    }

    [Fact]
    public async Task Rejects_invalid_limits_before_version_without_saving()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        var request = Request(seed);
        var fields = JsonSerializer.Serialize(request.Fields, JsonSerializerOptions.Web);
        var reasons = JsonSerializer.Serialize(request.RejectionReasons, JsonSerializerOptions.Web);
        foreach (var (value, message) in new (string?, string)[]
                 {
                     (null, "Este campo es obligatorio"),
                     ("null", "Este campo es obligatorio"),
                     ("0", "Debe ser mayor a 0"),
                     ("-1", "Debe ser mayor a 0"),
                     ("2.5", "Solo se aceptan números enteros positivos"),
                     ("\"diez\"", "Solo se aceptan números enteros positivos"),
                     ("3000000000", "Solo se aceptan números enteros positivos")
                 })
        {
            var limit = value is null ? "" : $",\"maxVisitorsPerRequest\":{value}";
            var json = $"{{\"version\":{seed.Version + 1},\"fields\":{fields},\"rejectionReasons\":{reasons}{limit}}}";
            using var response = await admin.PutAsync(Route, new StringContent(json, Encoding.UTF8, "application/json"));
            var error = await ErrorAsync(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
            Assert.Equal("maxVisitorsPerRequest", error.Field);
            var issue = Assert.Single(error.Fields);
            Assert.Equal("maxVisitorsPerRequest", issue.Field);
            Assert.Equal(message, issue.Message);
        }

        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(seed.Version, reread.Version);
        Assert.Equal(10, reread.MaxVisitorsPerRequest);
        Assert.Empty(await AuditsAsync(app, Updated));
    }

    [Fact]
    public async Task Allows_only_one_concurrent_save_and_rejects_a_stale_no_op()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        var results = await Task.WhenAll(admin.PutAsJsonAsync(Route, Request(seed, "mobilePhone")),
            admin.PutAsJsonAsync(Route, Request(seed, "email")));
        using var success = Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        using var conflict = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
        var error = await ErrorAsync(conflict, HttpStatusCode.Conflict, SaveVisitFormConfiguration.ConflictCode);
        Assert.Equal("La configuración fue modificada por otro usuario. Recarga la página para ver los cambios.",
            error.Message);
        var saved = await ReadAsync(success);
        using var stale = await admin.PutAsJsonAsync(Route, Request(saved) with { Version = seed.Version });
        await ErrorAsync(stale, HttpStatusCode.Conflict, SaveVisitFormConfiguration.ConflictCode);
        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(2, reread.Version);
        Assert.Single(reread.Sections.SelectMany(section => section.Fields), field => !field.Enabled);
        Assert.Single(await AuditsAsync(app, Updated));
    }

    [Fact]
    public async Task Adds_orders_renames_and_soft_deletes_custom_fields_with_one_audit_per_save()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;

        var first = await SaveAsync(seed, Custom("Número de empleado", "NUMBER"),
            Custom("Placa", "TEXT", "VISIT_DETAILS"));
        var employee = first.Sections[0].Fields[8];
        Assert.Equal("Número de empleado", employee.Name);
        Assert.Equal("NUMBER", employee.Type);
        Assert.Equal(7, employee.Id.Version);
        Assert.Null(employee.Key);
        Assert.False(employee.Predefined || employee.Locked || employee.Required);
        Assert.True(employee.Enabled);
        var plate = first.Sections[1].Fields[7];

        var second = await SaveAsync(first, Keep(employee, "BASIC"), Keep(plate, "VISIT_DETAILS"),
            Custom("Fecha de llegada", "DATE", "VISIT_DETAILS"));
        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(second.Version, reread.Version);
        Assert.Equal(new[] { "Placa", "Fecha de llegada" }, reread.Sections[1].Fields.Skip(7).Select(f => f.Name));
        var date = reread.Sections[1].Fields[8];

        using var combinedSave = await admin.PutAsJsonAsync(Route, Request(reread, maxVisitors: 12) with
        {
            CustomFields = [Keep(employee, "BASIC") with { Name = "Código", Required = true },
                Keep(date, "VISIT_DETAILS"), Custom("Otro", "TEXT")]
        });
        var third = await ReadAsync(combinedSave);
        Assert.Equal(12, third.MaxVisitorsPerRequest);
        reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(12, reread.MaxVisitorsPerRequest);
        Assert.DoesNotContain(reread.Sections.SelectMany(section => section.Fields), f => f.Id == plate.Id);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var configuration = await db.VisitFormConfigurations.Include(c => c.Fields).SingleAsync();
        var deleted = Assert.Single(configuration.Fields, f => f.Id == plate.Id);
        Assert.Equal("Placa", deleted.Name);
        Assert.Equal(TimeSpan.Zero, deleted.CreatedAt?.Offset);
        Assert.Equal(TimeSpan.Zero, deleted.DeletedAt?.Offset);
        Assert.True(deleted.DeletedAt >= deleted.CreatedAt);

        var audits = (await AuditsAsync(app, Updated)).OrderBy(audit => audit.OccurredAtUtc).ToArray();
        Assert.Equal(3, audits.Length);
        using var before = JsonDocument.Parse(audits[2].BeforeJson!);
        using var after = JsonDocument.Parse(audits[2].AfterJson!);
        Assert.Collection(before.RootElement.EnumerateArray(),
            field => AssertSnapshot(field, "Número de empleado", "BASIC", "NUMBER", false),
            field => AssertSnapshot(field, "Placa", "VISIT_DETAILS", "TEXT", false),
            limit => Assert.Equal(10, limit.GetProperty("maxVisitorsPerRequest").GetInt32()));
        Assert.Collection(after.RootElement.EnumerateArray(),
            field => AssertSnapshot(field, "Código", "BASIC", "NUMBER", true),
            field => AssertSnapshot(field, "Otro", "BASIC", "TEXT", false),
            limit => Assert.Equal(12, limit.GetProperty("maxVisitorsPerRequest").GetInt32()));

        var readded = await SaveAsync(third, [.. CopyCustom(third), Custom("Placa", "TEXT")]);
        Assert.NotEqual(plate.Id, readded.Sections[0].Fields[^1].Id);

        async Task<VisitFormResult> SaveAsync(VisitFormResult state, params VisitFormCustomFieldUpdate[] fields)
        {
            using var response = await admin.PutAsJsonAsync(Route, Request(state) with { CustomFields = fields });
            return await ReadAsync(response);
        }
    }

    [Fact]
    public async Task Validates_custom_fields_before_version_and_does_not_persist_invalid_changes()
    {
        await using var app = await StartAsync();
        using var admin = await ClientAsync(app, Admin);
        var seed = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;

        await InvalidAsync(seed, "customFields[0].name", "Ya existe un campo con este nombre",
            Custom(" nombres ", "TEXT"));
        await InvalidAsync(seed, "customFields[1].name", "Ya existe un campo con este nombre",
            Custom("Placa", "TEXT"), Custom("PLACA", "NUMBER", "VISIT_DETAILS"));
        await InvalidAsync(seed, "customFields[0].name", "Este campo es obligatorio", Custom("  ", "DATE"));
        await InvalidAsync(seed, "customFields[0].type", "Debes seleccionar una opción", Custom("Fecha", null));
        await InvalidAsync(seed, "customFields[0].type", null, Custom("Fecha", "BOOLEAN"));
        await InvalidAsync(seed, "customFields[0].name", null, Custom(new string('a', 101), "TEXT"));
        await InvalidAsync(seed, "customFields[0].required", null,
            Custom("Fecha", "DATE") with { Enabled = false, Required = true });
        await InvalidAsync(seed, "customFields[0].id", null, Custom("Fecha", "DATE") with { Id = Guid.NewGuid() });
        await InvalidAsync(seed, "customFields[0].section", null, Custom("Fecha", "DATE", "REJECTION"));
        Assert.Empty(await AuditsAsync(app, Updated));

        using var response = await admin.PutAsJsonAsync(Route, Request(seed) with { CustomFields = [Custom("Fecha", "DATE")] });
        var saved = await ReadAsync(response);
        var date = saved.Sections[0].Fields[^1];
        await InvalidAsync(saved, "customFields[0].type", "El tipo de campo no puede cambiar una vez creado.",
            Keep(date, "BASIC") with { Type = "TEXT" });
        await InvalidAsync(saved, "customFields[0].section", "El tipo de campo no puede cambiar una vez creado.",
            Keep(date, "VISIT_DETAILS"));

        var reread = (await admin.GetFromJsonAsync<VisitFormResult>(Route))!;
        Assert.Equal(saved.Version, reread.Version);
        Assert.Equal(date, Assert.Single(reread.Sections.SelectMany(section => section.Fields), f => !f.Predefined));
        Assert.Single(await AuditsAsync(app, Updated));

        async Task InvalidAsync(VisitFormResult state, string field, string? message,
            params VisitFormCustomFieldUpdate[] updates)
        {
            using var invalid = await admin.PutAsJsonAsync(Route, Request(state) with
            {
                Version = state.Version + 1,
                CustomFields = updates
            });
            var issue = Assert.Single((await ErrorAsync(invalid, HttpStatusCode.BadRequest, "VALIDATION_ERROR")).Fields);
            Assert.Equal(field, issue.Field);
            if (message is not null)
                Assert.Equal(message, issue.Message);
        }
    }

    private static VisitFormCustomFieldUpdate Custom(string name, string? type, string section = "BASIC") =>
        new(null, section, name, type, true, false);

    private static VisitFormCustomFieldUpdate Keep(VisitFormFieldResult field, string section) =>
        new(field.Id, section, field.Name, field.Type, field.Enabled, field.Required);

    private static IEnumerable<VisitFormCustomFieldUpdate> CopyCustom(VisitFormResult form) =>
        form.Sections.SelectMany(section => section.Fields.Where(field => !field.Predefined)
            .Select(field => Keep(field, section.Section)));

    private static void AssertSnapshot(JsonElement field, string name, string section, string type, bool required)
    {
        Assert.Equal(name, field.GetProperty("name").GetString());
        Assert.Equal(section, field.GetProperty("section").GetString());
        Assert.Equal(type, field.GetProperty("type").GetString());
        Assert.True(field.GetProperty("enabled").GetBoolean());
        Assert.Equal(required, field.GetProperty("required").GetBoolean());
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        useTestServer: false);

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static VisitFormSaveRequest Request(VisitFormResult result, string? disable = null, int? maxVisitors = null) =>
        new(result.Version, result.Sections.SelectMany(section => section.Fields).Where(field => field.Predefined).Select(field =>
            new VisitFormFieldUpdate(field.Key, field.Key != disable && field.Enabled, field.Required)).ToArray(),
            JsonSerializer.SerializeToElement(maxVisitors ?? result.MaxVisitorsPerRequest),
            result.RejectionReasons.Select(reason => new VisitFormRejectionReasonUpdate(reason.Id, reason.Active))
                .ToArray());

    private static VisitFormFieldResult Field(VisitFormResult result, string key) =>
        result.Sections.SelectMany(section => section.Fields).Single(field => field.Key == key);

    private static async Task<VisitFormResult> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<VisitFormResult>())!;
    }

    private static async Task<ApiError> ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal(code, error.Error);
        return error;
    }

    private static async Task<List<AuditRecord>> AuditsAsync(WebApplication app, string action)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        return await db.Set<AuditRecord>().AsNoTracking().Where(record => record.Action == action).ToListAsync();
    }

    private static void AssertFlags(string json, bool enabled)
    {
        using var document = JsonDocument.Parse(json);
        var field = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("mobilePhone", field.GetProperty("key").GetString());
        Assert.Equal(enabled, field.GetProperty("enabled").GetBoolean());
        Assert.False(field.GetProperty("required").GetBoolean());
    }
}
