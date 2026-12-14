using System.Security.Claims;
using AccessQr.IdentityAccess.Permissions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AccessQr.IdentityAccess.Endpoints;

public static class PermissionEndpoints
{
    public static IEndpointRouteBuilder MapPermissionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/me/permissions", async (HttpContext context, GetEffectivePermissions query,
                CancellationToken cancellationToken) =>
            TypedResults.Ok(await query.HandleAsync(context.User.FindFirstValue("sub"),
                context.User.FindFirstValue("email"), cancellationToken)))
            .RequireAuthorization();
        return endpoints;
    }
}
