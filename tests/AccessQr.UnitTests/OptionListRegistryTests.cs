using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class OptionListRegistryTests
{
    [Theory]
    [InlineData("request-statuses",
        "APPROVED|APPROVED_PARTIAL|PENDING|REJECTED|NO_APPROVAL_REQUIRED|NO_DECISION_TAKEN|CANCELLED",
        "Aprobada|Aprobada parcial|Pendiente|Rechazada|Sin aprobación requerida|Decisión no tomada|Cancelada",
        "Approved|Partially approved|Pending|Rejected|No approval required|No decision taken|Cancelled")]
    [InlineData("approval-history-statuses",
        "APPROVED|APPROVED_PARTIAL|PENDING|REJECTED|NO_DECISION_TAKEN|CANCELLED",
        "Aprobada|Aprobada parcial|Pendiente|Rechazada|Decisión no tomada|Cancelada",
        "Approved|Partially approved|Pending|Rejected|No decision taken|Cancelled")]
    [InlineData("qr-statuses", "ACTIVE|USED|EXPIRED|CANCELLED", "Activo|Usado|Expirado|Cancelado",
        "Active|Used|Expired|Cancelled")]
    [InlineData("login-methods", "EXTERNAL_CREDENTIALS|SSO", "Credenciales Externas|SSO / Active Directory",
        "External Credentials|SSO / Active Directory")]
    [InlineData("login-platforms", "BACKOFFICE|WEBAPP", "BackOffice|Web App", "Backoffice|Web App")]
    [InlineData("building-admin-types", "PRINCIPAL|SECONDARY", "Principal|Secundario", "Primary|Secondary")]
    [InlineData("invitation-statuses", "PENDING|CONFIRMED|EXPIRED", "Pendiente|Confirmada|Expirada",
        "Pending|Confirmed|Expired")]
    [InlineData("building-admin-assignment-states", "ASSIGNED|PENDING_ASSIGNMENT",
        "Asignado|Pendiente de asignar", "Assigned|Pending assignment")]
    public async Task Fixed_lists_have_ordered_codes_and_localized_labels(string key, string codes, string es, string en)
    {
        using var services = new ServiceCollection().AddOptionLists().BuildServiceProvider();
        using var scope = services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IOptionListRegistry>();

        Assert.Equal(Items(codes, es), await registry.GetAsync(key, "es"));
        Assert.Equal(Items(codes, en), await registry.GetAsync(key, "en"));
    }

    [Fact]
    public async Task Registry_resolves_scoped_providers_and_distinguishes_empty_lists_from_unknown_keys()
    {
        using var services = new ServiceCollection().AddOptionLists()
            .AddScoped<IOptionListProvider, TestOptionListProvider>()
            .BuildServiceProvider(validateScopes: true);
        using var scope = services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IOptionListRegistry>();
        var provider = Assert.IsType<TestOptionListProvider>(scope.ServiceProvider.GetRequiredService<IOptionListProvider>());
        using var cancellation = new CancellationTokenSource();

        Assert.Empty((await registry.GetAsync("test-dynamic-list", "en", cancellation.Token))!);
        Assert.Equal("en", provider.Language);
        Assert.Equal(cancellation.Token, provider.CancellationToken);

        provider.Options = [new("TEST", "Prueba")];
        Assert.Equal(provider.Options, await registry.GetAsync("test-dynamic-list"));
        Assert.Equal("es", provider.Language);
        Assert.Null(await registry.GetAsync("unknown-list"));
    }

    [Fact]
    public async Task Fixed_values_accepts_repeated_codes_and_rejects_non_options()
    {
        using var services = new ServiceCollection().AddOptionLists().BuildServiceProvider();
        using var scope = services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IOptionListRegistry>();
        const string key = "request-statuses";
        const string field = "statuses";

        var valid = new ListParameters([KeyValuePair.Create(field, new[] { "PENDING", "REJECTED" })]);
        Assert.Equal(["PENDING", "REJECTED"], await valid.FixedValuesAsync(field, registry, key));
        Assert.Empty(await new ListParameters([]).FixedValuesAsync(field, registry, key));

        foreach (var value in new[] { "ERROR_QR", "PENDING,REJECTED", "Pendiente", "" })
        {
            var invalid = new ListParameters([KeyValuePair.Create(field, new[] { value })]);
            var error = await Assert.ThrowsAsync<ListValidationException>(
                () => invalid.FixedValuesAsync(field, registry, key));
            Assert.Equal(field, Assert.Single(error.Errors).PropertyName);
        }
    }

    private static OptionItem[] Items(string codes, string labels) =>
        codes.Split('|').Zip(labels.Split('|'), (code, label) => new OptionItem(code, label)).ToArray();

    private sealed class TestOptionListProvider : IOptionListProvider
    {
        public string Key => "test-dynamic-list";
        public IReadOnlyList<OptionItem> Options { get; set; } = [];
        public string? Language { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<IReadOnlyList<OptionItem>> GetAsync(string language, CancellationToken cancellationToken)
        {
            Language = language;
            CancellationToken = cancellationToken;
            return Task.FromResult(Options);
        }
    }
}
