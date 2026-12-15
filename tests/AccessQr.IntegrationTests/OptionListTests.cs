using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AccessQr.Api.Options;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class OptionListTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Path = "/api/v1/options";
    private const string FilterPath = "/test/fixed-value-filter";

    [Fact]
    public async Task Option_lists_are_ordered_and_localized_for_signed_in_users()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var anonymous = await client.GetAsync($"{Path}/request-statuses");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        output.WriteLine($"GET request-statuses (no token) -> {(int)anonymous.StatusCode}");

        await SignInAdminAsync(client);
        await AssertOptionsAsync(client, "request-statuses",
            "APPROVED|APPROVED_PARTIAL|PENDING|REJECTED|NO_APPROVAL_REQUIRED|NO_DECISION_TAKEN|CANCELLED",
            "Aprobada|Aprobada parcial|Pendiente|Rechazada|Sin aprobación requerida|Decisión no tomada|Cancelada");
        await AssertOptionsAsync(client, "approval-history-statuses",
            "APPROVED|APPROVED_PARTIAL|PENDING|REJECTED|NO_DECISION_TAKEN|CANCELLED",
            "Aprobada|Aprobada parcial|Pendiente|Rechazada|Decisión no tomada|Cancelada");
        await AssertOptionsAsync(client, "qr-statuses", "ACTIVE|USED|EXPIRED|CANCELLED", "Activo|Usado|Expirado|Cancelado");
        await AssertOptionsAsync(client, "login-methods", "EXTERNAL_CREDENTIALS|SSO",
            "Credenciales Externas|SSO / Active Directory");
        await AssertOptionsAsync(client, "login-platforms", "BACKOFFICE|WEBAPP", "BackOffice|Web App");
        await AssertOptionsAsync(client, "building-admin-types", "PRINCIPAL|SECONDARY", "Principal|Secundario");
        await AssertOptionsAsync(client, "invitation-statuses", "PENDING|CONFIRMED|EXPIRED", "Pendiente|Confirmada|Expirada");
        await AssertOptionsAsync(client, "building-admin-assignment-states", "ASSIGNED|PENDING_ASSIGNMENT",
            "Asignado|Pendiente de asignar");

        await AssertOptionsAsync(client, "request-statuses",
            "APPROVED|APPROVED_PARTIAL|PENDING|REJECTED|NO_APPROVAL_REQUIRED|NO_DECISION_TAKEN|CANCELLED",
            "Approved|Partially approved|Pending|Rejected|No approval required|No decision taken|Cancelled", "en");
        await AssertOptionsAsync(client, "login-platforms", "BACKOFFICE|WEBAPP", "Backoffice|Web App", "en");
        await AssertOptionsAsync(client, "qr-statuses", "ACTIVE|USED|EXPIRED|CANCELLED", "Active|Used|Expired|Cancelled",
            "es;q=0.5, en-US;q=0.9");
        await AssertOptionsAsync(client, "qr-statuses", "ACTIVE|USED|EXPIRED|CANCELLED", "Activo|Usado|Expirado|Cancelado", "fr");

        using var missing = await client.GetAsync($"{Path}/unknown-list");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var error = Assert.IsType<ApiError>(await missing.Content.ReadFromJsonAsync<ApiError>());
        Assert.Equal("OPTION_LIST_NOT_FOUND", error.Error);
        Assert.Equal("No se encontró la lista de opciones.", error.Message);
        Assert.Null(error.Field);
        Assert.Empty(error.Fields);
        output.WriteLine($"GET unknown-list -> {(int)missing.StatusCode} {error.Error}");

        var keycloak = fixtures.Keycloak;
        var tenant = await keycloak.SignInAsync("tenant.admin@example.com", keycloak.TenantAdminPassword,
            keycloak.TenantAdminOtpSecret, clientId: KeycloakFixture.WebAppClient);
        Assert.NotNull(tenant.Token);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tenant.Token);
        await AssertOptionsAsync(client, "qr-statuses", "ACTIVE|USED|EXPIRED|CANCELLED", "Activo|Usado|Expirado|Cancelado");
        output.WriteLine("GET qr-statuses also succeeded with a WebApp token.");
    }

    [Fact]
    public async Task List_filter_validates_registry_codes_and_accepts_repeatable_query_parameters()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        await SignInAdminAsync(client);

        Assert.Empty((await client.GetFromJsonAsync<string[]>(FilterPath))!);
        var statuses = Assert.IsType<string[]>(
            await client.GetFromJsonAsync<string[]>($"{FilterPath}?statuses=PENDING&statuses=REJECTED"));
        Assert.Equal(["PENDING", "REJECTED"], statuses);
        output.WriteLine($"GET {FilterPath}?statuses=PENDING&statuses=REJECTED -> {string.Join(", ", statuses)}");

        using var invalid = await client.GetAsync($"{FilterPath}?statuses=ERROR_QR");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var error = Assert.IsType<ApiError>(await invalid.Content.ReadFromJsonAsync<ApiError>());
        Assert.Equal("VALIDATION_ERROR", error.Error);
        Assert.Equal("statuses", error.Field);
        Assert.Equal("statuses", Assert.Single(error.Fields).Field);
        output.WriteLine($"GET {FilterPath}?statuses=ERROR_QR -> {(int)invalid.StatusCode} {error.Error} ({error.Field})");
    }

    private Task<WebApplication> StartAsync() => BackendHost.StartAsync(fixtures.NewDatabase(),
        settings: new Dictionary<string, string?> { ["Auth:Authority"] = fixtures.Keycloak.Authority },
        configureServices: services => services.AddOptionLists(),
        mapEndpoints: app =>
        {
            app.MapOptionListEndpoints();
            app.MapGet(FilterPath, async (HttpRequest request, IOptionListRegistry registry, CancellationToken cancellationToken) =>
                {
                    var parameters = new ListParameters(request.Query.Select(pair =>
                        KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                    return await parameters.FixedValuesAsync("statuses", registry, "request-statuses", cancellationToken);
                })
                .RequireAuthorization();
        });

    private async Task SignInAdminAsync(HttpClient client)
    {
        var admin = await fixtures.Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com");
        Assert.NotNull(admin.Token);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin.Token);
    }

    private async Task AssertOptionsAsync(HttpClient client, string key, string codes, string labels, string? language = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}/{key}");
        if (language is not null)
            request.Headers.AcceptLanguage.ParseAdd(language);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var options = Assert.IsType<OptionItem[]>(await response.Content.ReadFromJsonAsync<OptionItem[]>());
        Assert.Equal(codes.Split('|'), options.Select(option => option.Value));
        Assert.Equal(labels.Split('|'), options.Select(option => option.Label));
        output.WriteLine($"GET {key} ({language ?? "default"}) -> {(int)response.StatusCode}: " +
            string.Join(", ", options.Select(option => $"{option.Value}: {option.Label}")));
    }
}
