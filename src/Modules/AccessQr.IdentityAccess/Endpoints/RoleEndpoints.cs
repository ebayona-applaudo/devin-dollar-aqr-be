using System.Security.Claims;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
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
    public static IEndpointRouteBuilder MapRoleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/roles", async (HttpRequest request, IMessageBus bus, UserTimeOffset offset,
                CancellationToken cancellationToken) =>
            {
                var parameters = new ListParameters(request.Query.Select(pair =>
                    KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                var page = parameters.ReadPage(ListRolesHandler.SortKeys);
                var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE", "ARCHIVED") ?? "ACTIVE";
                var (minimum, maximum) = parameters.NumericRange("minActiveUserCount", "maxActiveUserCount");
                var created = ListQuery.ToUtcRange(offset, parameters.DateRange("createdFrom", "createdTo"),
                    "createdFrom", "createdTo");
                var updated = ListQuery.ToUtcRange(offset, parameters.DateRange("updatedFrom", "updatedTo"),
                    "updatedFrom", "updatedTo");
                var query = new ListRoles(page, tab, parameters.Text("name"), minimum, maximum,
                    created.From, created.To, updated.From, updated.To);

                return TypedResults.Ok(await bus.InvokeAsync<RoleListResult>(query, cancellationToken));
            })
            .RequireBackofficePermission("ROLES_ADMINISTRATION:READ");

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

        endpoints.MapGet("/api/v1/roles/permissions/catalog", async (IdentityAccessDbContext db,
                CancellationToken cancellationToken) => TypedResults.Ok(await RolePermissionCatalog.ReadAsync(db, cancellationToken)))
            .RequireBackofficePermission("ROLES_ADMINISTRATION:READ");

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
                "ROLES_ADMINISTRATION:READ"]);
        return endpoints;
    }
}
