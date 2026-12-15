using Microsoft.Extensions.DependencyInjection;

namespace AccessQr.SharedKernel.Options;

public sealed record OptionItem(string Value, string Label);

public interface IOptionListProvider
{
    string Key { get; }

    Task<IReadOnlyList<OptionItem>> GetAsync(string language, CancellationToken cancellationToken);
}

public interface IOptionListRegistry
{
    Task<IReadOnlyList<OptionItem>?> GetAsync(string key, string? language = null,
        CancellationToken cancellationToken = default);
}

public static class OptionListServices
{
    public static IServiceCollection AddOptionLists(this IServiceCollection services) =>
        services.AddScoped<IOptionListRegistry, OptionListRegistry>();
}

internal sealed class OptionListRegistry(IEnumerable<IOptionListProvider> providers) : IOptionListRegistry
{
    private sealed record LocalizedOption(string Value, string Spanish, string English);

    private static readonly LocalizedOption[] RequestStatuses =
    [
        new("APPROVED", "Aprobada", "Approved"),
        new("APPROVED_PARTIAL", "Aprobada parcial", "Partially approved"),
        new("PENDING", "Pendiente", "Pending"),
        new("REJECTED", "Rechazada", "Rejected"),
        new("NO_APPROVAL_REQUIRED", "Sin aprobación requerida", "No approval required"),
        new("NO_DECISION_TAKEN", "Decisión no tomada", "No decision taken"),
        new("CANCELLED", "Cancelada", "Cancelled")
    ];

    private static readonly Dictionary<string, LocalizedOption[]> FixedLists = new(StringComparer.Ordinal)
    {
        ["request-statuses"] = RequestStatuses,
        ["approval-history-statuses"] = RequestStatuses.Where(item => item.Value != "NO_APPROVAL_REQUIRED").ToArray(),
        ["qr-statuses"] =
        [
            new("ACTIVE", "Activo", "Active"),
            new("USED", "Usado", "Used"),
            new("EXPIRED", "Expirado", "Expired"),
            new("CANCELLED", "Cancelado", "Cancelled")
        ],
        ["login-methods"] =
        [
            new("EXTERNAL_CREDENTIALS", "Credenciales Externas", "External Credentials"),
            new("SSO", "SSO / Active Directory", "SSO / Active Directory")
        ],
        ["login-platforms"] =
        [
            new("BACKOFFICE", "BackOffice", "Backoffice"),
            new("WEBAPP", "Web App", "Web App")
        ],
        ["building-admin-types"] =
        [
            new("PRINCIPAL", "Principal", "Primary"),
            new("SECONDARY", "Secundario", "Secondary")
        ],
        ["invitation-statuses"] =
        [
            new("PENDING", "Pendiente", "Pending"),
            new("CONFIRMED", "Confirmada", "Confirmed"),
            new("EXPIRED", "Expirada", "Expired")
        ],
        ["building-admin-assignment-states"] =
        [
            new("ASSIGNED", "Asignado", "Assigned"),
            new("PENDING_ASSIGNMENT", "Pendiente de asignar", "Pending assignment")
        ]
    };

    public async Task<IReadOnlyList<OptionItem>?> GetAsync(string key, string? language = null,
        CancellationToken cancellationToken = default)
    {
        var english = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);
        if (FixedLists.TryGetValue(key, out var fixedList))
            return fixedList.Select(item => new OptionItem(item.Value, english ? item.English : item.Spanish)).ToArray();

        var provider = providers.SingleOrDefault(provider => provider.Key == key);
        return provider is null ? null : await provider.GetAsync(english ? "en" : "es", cancellationToken);
    }
}
