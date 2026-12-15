using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace AccessQr.IdentityAccess.Endpoints;

public static class RoleEndpoints
{
    private const string ReadPermission = "ROLES_ADMINISTRATION:READ";
    private static readonly CsvColumn<RoleListItem>[] Columns =
    [
        new("Nombre del rol", row => row.Name),
        new("Descripción", row => row.Description),
        new("N° de usuarios", row => row.ActiveUserCount),
        new("Fecha y hora de creación", row => row.CreatedAt),
        new("Fecha y hora de Modificación", row => row.UpdatedAt)
    ];

    public static IEndpointRouteBuilder MapRoleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/roles", async (HttpRequest request, IMessageBus bus, UserTimeOffset offset,
                CancellationToken cancellationToken) =>
            {
                var query = ReadQuery(request, offset, paged: true);
                return TypedResults.Ok(await bus.InvokeAsync<RoleListResult>(query, cancellationToken));
            })
            .RequireBackofficePermission(ReadPermission);

        endpoints.MapGet("/api/v1/roles/export", (HttpContext context, IdentityAccessDbContext db,
                UserTimeOffset offset, CsvExporter exporter, CancellationToken cancellationToken) =>
            {
                var query = ReadQuery(context.Request, offset, paged: false);
                var tab = query.Tab switch
                {
                    "INACTIVE" => "Inactivos",
                    "ARCHIVED" => "Archivados",
                    _ => "Activos"
                };
                return exporter.ExportAsync(context, db, ListRolesHandler.OrderedRows(query, db),
                    new CsvExport<RoleListItem>("Roles", tab, Columns), cancellationToken);
            })
            .RequireBackofficePermission(ReadPermission);
        return endpoints;
    }

    private static ListRoles ReadQuery(HttpRequest request, UserTimeOffset offset, bool paged)
    {
        var parameters = new ListParameters(request.Query.Select(pair =>
            KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
        var page = paged ? parameters.ReadPage(ListRolesHandler.SortKeys) : parameters.ReadSort(ListRolesHandler.SortKeys);
        var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE", "ARCHIVED") ?? "ACTIVE";
        var (minimum, maximum) = parameters.NumericRange("minActiveUserCount", "maxActiveUserCount");
        var created = ListQuery.ToUtcRange(offset, parameters.DateRange("createdFrom", "createdTo"),
            "createdFrom", "createdTo");
        var updated = ListQuery.ToUtcRange(offset, parameters.DateRange("updatedFrom", "updatedTo"),
            "updatedFrom", "updatedTo");
        return new ListRoles(page, tab, parameters.Text("name"), minimum, maximum,
            created.From, created.To, updated.From, updated.To);
    }
}
