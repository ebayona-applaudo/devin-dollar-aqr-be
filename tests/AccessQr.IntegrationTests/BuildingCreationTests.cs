using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Catalogs.Queries;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence;
using AccessQr.People;
using AccessQr.People.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BuildingCreationTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/buildings";
    private const string Principal = "dc.host@dollarcity.com";
    private const string Secondary = "approver.main@dollarcity.com";
    private const string NewEmployee = "nuevo.empleado@dollarcity.com";

    [Fact]
    public async Task Creates_building_with_two_assignments_audits_and_invitations()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app);
        Assert.Equal("ED-003", (await client.GetFromJsonAsync<JsonElement>($"{Path}/form-settings"))
            .GetProperty("nextCodePreview").GetString());
        var created = await CreateAsync(client, Principal, [Secondary], sendInvitation: true);
        Assert.Equal("ED-003", created.Code);
        Assert.Equal("Torre Norte", created.Name);
        Assert.Equal("Centro", created.Address);
        Assert.Equal(new[] { "PRINCIPAL", "SECONDARY" }, created.Administrators.Select(admin => admin.Type));
        Assert.Equal("ED-004", (await client.GetFromJsonAsync<JsonElement>($"{Path}/form-settings"))
            .GetProperty("nextCodePreview").GetString());

        await using var scope = app.Services.CreateAsyncScope();
        var people = scope.ServiceProvider.GetRequiredService<PeopleDbContext>();
        var rows = await people.BuildingAdministrators.Where(row => row.BuildingId == created.Id).ToArrayAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal(BuildingAssignmentState.ASSIGNED, row.AssignmentState);
            Assert.Equal(BuildingInvitationStatus.PENDING, row.InvitationStatus);
            Assert.Equal(64, row.InvitationLinkHash!.Length);
            Assert.Equal(TimeSpan.FromDays(7), row.InvitationExpiresAt - row.InvitationSentAt);
        });
        Assert.Equal(new[] { "ADM-004", "ADM-005" }, rows.Select(row => row.Code).Order());
        var ids = rows.Select(row => row.Id.ToString()).Append(created.Id.ToString()).ToArray();
        var audit = await people.Set<AuditRecord>().Where(row => ids.Contains(row.EntityId)).ToArrayAsync();
        Assert.Single(audit, item => item.Action == "Crear edificio");
        Assert.Equal(2, audit.Count(item => item.Action == "Asignar administrador de edificio"));
        Assert.All(audit, item => Assert.DoesNotContain("/invitacion/", item.AfterJson));

        var notifications = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (await notifications.Notifications.CountAsync(item => item.Status == NotificationStatus.Sent, deadline.Token) < 2)
            await Task.Delay(100, deadline.Token);
        using var mailpit = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        foreach (var email in new[] { Principal, Secondary })
        {
            var inbox = await mailpit.GetFromJsonAsync<JsonElement>($"/api/v1/search?query=to:{Uri.EscapeDataString(email)}");
            var summary = Assert.Single(inbox.GetProperty("messages").EnumerateArray());
            Assert.Equal("Invitación a AccessQR – Administrador de edificio", summary.GetProperty("Subject").GetString());
            var message = await mailpit.GetFromJsonAsync<JsonElement>($"/api/v1/message/{summary.GetProperty("ID").GetString()}");
            Assert.Contains("ED-003", message.GetProperty("HTML").GetString());
            output.WriteLine($"Mailpit: one building invitation for {email}, referencing ED-003.");
        }
    }

    [Fact]
    public async Task Keeps_existing_invitation_and_provisions_an_account_without_sending()
    {
        var directory = new FakeCorporateDirectory(
        [
            new("new", "Nueva Persona", "Nueva", "Persona", NewEmployee, NewEmployee, "Operaciones", true),
            new("existing", "Beatriz Hernández", "Beatriz", "Hernández", "building.admin@dollarcity.com",
                "building.admin@dollarcity.com", null, true)
        ]);
        await using var app = await StartAsync(directory);
        using var client = await ClientAsync(app);
        var confirmed = await CreateAsync(client, "building.admin@dollarcity.com", [], sendInvitation: true);
        var inactive = await CreateAsync(client, NewEmployee, [], sendInvitation: false, status: "INACTIVE");
        var inactiveList = await client.GetFromJsonAsync<BuildingListResult>(Path + "?tab=INACTIVE");
        Assert.Equal(inactive.Id, Assert.Single(inactiveList!.Items).Id);
        await using var scope = app.Services.CreateAsyncScope();
        var people = scope.ServiceProvider.GetRequiredService<PeopleDbContext>();
        var existing = await people.BuildingAdministrators.SingleAsync(row => row.BuildingId == confirmed.Id);
        Assert.Equal(BuildingInvitationStatus.CONFIRMED, existing.InvitationStatus);
        var added = await people.BuildingAdministrators.SingleAsync(row => row.BuildingId == inactive.Id);
        Assert.Null(added.InvitationLinkHash);
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await identity.Users.Include(row => row.Roles).SingleAsync(row => row.Email == NewEmployee);
        Assert.Equal(added.UserId, user.Id);
        Assert.Equal(("Nueva", "Persona", "Operaciones", "Dollarcity", "Active"),
            (user.GivenName, user.Surname, user.Department, user.Origin.ToString(), user.Status.ToString()));
        Assert.Null(user.BusinessCode);
        Assert.Empty(user.Roles);
        var existingId = existing.UserId.ToString();
        var newId = user.Id.ToString();
        var provision = Assert.Single(await identity.Set<AuditRecord>()
            .Where(record => record.Action == "provision" && (record.EntityId == newId || record.EntityId == existingId))
            .ToListAsync());
        Assert.Equal(newId, provision.EntityId);
        Assert.Equal("User", provision.EntityType);
        using var details = JsonDocument.Parse(provision.AfterJson!);
        Assert.Equal(NewEmployee, details.RootElement.GetProperty("email").GetString());
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications.ToListAsync());
    }

    [Fact]
    public async Task Rejects_invalid_accounts_rules_and_directory_errors_before_allocating_a_code()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app);
        await CheckAsync(await client.PostAsJsonAsync(Path, Request(null, [Secondary])), 409, "BUILDING_HAS_NO_PRINCIPAL_ADMIN");
        await CheckAsync(await client.PostAsJsonAsync(Path, Request(Principal, [Principal.ToUpperInvariant()])), 409,
            "USER_ALREADY_PRINCIPAL_FOR_BUILDING");
        await CheckAsync(await client.PostAsJsonAsync(Path, Request(Principal, [Secondary, Secondary])), 409, "DUPLICATE_BUILDING_ADMIN");
        await CheckAsync(await client.PostAsJsonAsync(Path, Request(Principal, Enumerable.Range(0, 20)
            .Select(i => $"user{i}@dollarcity.com").ToArray())), 400, "VALIDATION_ERROR");
        foreach (var email in new[] { "ad.disabled@dollarcity.com", "tenant.admin@example.com" })
            await CheckAsync(await client.PostAsJsonAsync(Path, Request(email, [])), 404, "AD_EMPLOYEE_NOT_FOUND");
        await CheckAsync(await client.GetAsync($"{Path}/admin-candidates?search=a"), 400, "QUERY_TOO_SHORT");
        var results = await client.GetFromJsonAsync<JsonElement>($"{Path}/admin-candidates?search=romero");
        Assert.Contains("dual.role@dollarcity.com", results.GetRawText());
        var disabled = await client.GetFromJsonAsync<JsonElement>($"{Path}/admin-candidates?search=ad.disabled");
        Assert.Equal(0, disabled.GetProperty("total").GetInt32());
        var directory = (FakeCorporateDirectory)app.Services.GetRequiredService<ICorporateDirectory>();
        foreach (var (reason, status, code) in new[]
                 {
                     (DirectoryUnavailableReason.Unreachable, 502, "AD_SERVICE_UNAVAILABLE"),
                     (DirectoryUnavailableReason.Timeout, 504, "AD_TIMEOUT")
                 })
        {
            directory.MakeUnavailable(reason);
            await CheckAsync(await client.GetAsync($"{Path}/admin-candidates?search=romero"), status, code);
            await CheckAsync(await client.PostAsJsonAsync(Path, Request(Principal, [])), status, code);
        }
        using var limited = await ClientAsync(app, "bo.limited@dollarcity.com");
        await CheckAsync(await limited.GetAsync($"{Path}/admin-candidates?search=romero"), 403, "FORBIDDEN");
        await CheckAsync(await limited.PostAsJsonAsync(Path, Request(Principal, [])), 403, "FORBIDDEN");
        await CheckAsync(await limited.GetAsync($"{Path}/form-settings"), 403, "FORBIDDEN");
        Assert.Equal("ED-003", (await client.GetFromJsonAsync<JsonElement>($"{Path}/form-settings"))
            .GetProperty("nextCodePreview").GetString());
        var list = await client.GetFromJsonAsync<BuildingListResult>(Path);
        Assert.Equal(2, list!.Counters.Active);
    }

    [Fact]
    public async Task Candidate_search_filters_ineligible_users_before_applying_the_result_limit()
    {
        var ineligible = Enumerable.Range(0, 20).Select(number => new DirectoryUser(number.ToString(),
            $"Employee {number:D2}", null, null, null, $"other{number}@{(number % 2 == 0 ? "dollarcity.com" : "example.com")}",
            null, number % 2 != 0));
        var candidate = new DirectoryUser("eligible", "Employee Z", "Employee", "Z", NewEmployee, NewEmployee, null, true);
        await using var app = await StartAsync(new FakeCorporateDirectory([..ineligible, candidate]));
        using var client = await ClientAsync(app);

        var answer = await client.GetFromJsonAsync<JsonElement>($"{Path}/admin-candidates?search=employee");

        Assert.Equal(1, answer.GetProperty("total").GetInt32());
        Assert.Equal(NewEmployee, Assert.Single(answer.GetProperty("results").EnumerateArray()).GetProperty("email").GetString());
    }

    [Fact]
    public async Task Concurrent_creates_allocate_distinct_codes()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app);
        var created = await Task.WhenAll(CreateAsync(client, Principal, []), CreateAsync(client, Secondary, []));
        Assert.Equal(new[] { "ED-003", "ED-004" }, created.Select(item => item.Code).Order());
    }

    private Task<WebApplication> StartAsync(FakeCorporateDirectory? directory = null) =>
        BackendHost.StartAsync(fixtures.NewDatabase(), useTestServer: false, settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = fixtures.Keycloak.Authority,
            ["Smtp:Host"] = fixtures.Keycloak.MailpitHost,
            ["Smtp:Port"] = fixtures.Keycloak.MailpitSmtpPort.ToString(),
            ["Smtp:Security"] = "None",
            ["Smtp:SenderAddress"] = "notifications@example.test",
            ["Email:WebAppBaseUrl"] = "https://web.example.test"
        }, configureServices: services =>
        {
            if (directory is not null)
                services.AddSingleton<ICorporateDirectory>(directory);
        });

    private async Task<HttpClient> ClientAsync(WebApplication app, string email = "sysadmin@dollarcity.com")
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("x-offset", "-6");
        return client;
    }

    private static object Request(string? principal, string[] secondary, bool sendInvitation = false, string status = "ACTIVE") =>
        new { name = " Torre Norte ", address = " Centro ", status, principalAdminEmail = principal,
            secondaryAdminEmails = secondary, sendInvitation };

    private async Task<BuildingListItem> CreateAsync(HttpClient client, string principal, string[] secondary,
        bool sendInvitation = false, string status = "ACTIVE")
    {
        using var response = await client.PostAsJsonAsync(Path, Request(principal, secondary, sendInvitation, status));
        var body = await response.Content.ReadAsStringAsync();
        output.WriteLine($"POST {Path} → {(int)response.StatusCode} {body}");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BuildingListItem>())!;
    }

    private async Task CheckAsync(HttpResponseMessage response, int status, string code)
    {
        using (response)
        {
            output.WriteLine($"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} → " +
                $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<ApiError>())!.Error);
        }
    }
}
