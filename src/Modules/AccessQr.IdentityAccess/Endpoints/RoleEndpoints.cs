using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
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
        return endpoints;
    }
}
