using System.Security.Claims;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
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

        endpoints.MapPost("/api/v1/roles", async (CreateRoleRequest request, HttpContext context,
                GetEffectivePermissions permissions, IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock,
                CancellationToken cancellationToken) =>
            {
                var actor = await permissions.HandleAsync(context.User.FindFirstValue("sub"),
                    context.User.FindFirstValue("email"), cancellationToken);
                var role = await CreateRole.ExecuteAsync(request, actor.UserId, context.Connection.RemoteIpAddress?.ToString(),
                    context.TraceIdentifier, db, audit, clock, cancellationToken);
                return TypedResults.Json(role, statusCode: StatusCodes.Status201Created);
            })
            .RequireBackofficePermission("ROLES_ADMINISTRATION:CREATE");

        endpoints.MapGet("/api/v1/roles/{id:guid}", async (Guid id, IdentityAccessDbContext db,
                CancellationToken cancellationToken) =>
            TypedResults.Ok(await RoleDetails.ReadAsync(id, db, cancellationToken)))
            .RequireBackofficePermission(ReadPermission);

        endpoints.MapPatch("/api/v1/roles/{id:guid}", async (Guid id, EditRoleRequest request, HttpContext context,
                GetEffectivePermissions permissions, IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock,
                PermissionCacheEviction eviction, CancellationToken cancellationToken) =>
            {
                var actor = await permissions.HandleAsync(context.User.FindFirstValue("sub"),
                    context.User.FindFirstValue("email"), cancellationToken);
                var role = await EditRole.ExecuteAsync(id, request, actor.UserId, context.Connection.RemoteIpAddress?.ToString(),
                    context.TraceIdentifier, db, audit, clock, eviction, cancellationToken);
                return TypedResults.Ok(role);
            })
            .RequireBackofficePermission("ROLES_ADMINISTRATION:UPDATE");

        endpoints.MapGet("/api/v1/roles/permissions/catalog", async (IdentityAccessDbContext db,
                CancellationToken cancellationToken) => TypedResults.Ok(await RolePermissionCatalog.ReadAsync(db, cancellationToken)))
            .RequireBackofficePermission(ReadPermission);

        endpoints.MapGet("/api/v1/roles/catalog", async (IdentityAccessDbContext db, CancellationToken cancellationToken) =>
            TypedResults.Ok(new
            {
                Roles = await db.BackofficeRoles.AsNoTracking()
                    .Where(role => role.Status == RoleStatus.Active && role.ArchivedAt == null)
                    .OrderBy(role => role.Name)
                    .Select(role => new PermissionRole(role.Id, role.Name))
                    .ToArrayAsync(cancellationToken)
            }))
            .RequireBackofficePermission(["USERS_ADMINISTRATION:CREATE", "USERS_ADMINISTRATION:UPDATE",
                ReadPermission]);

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
