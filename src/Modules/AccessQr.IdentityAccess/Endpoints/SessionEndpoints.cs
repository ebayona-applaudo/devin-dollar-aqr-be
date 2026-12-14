using System.Security.Claims;
using AccessQr.IdentityAccess.Commands;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AccessQr.IdentityAccess.Endpoints;

public static class SessionEndpoints
{
    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/auth/session", async (ClaimsPrincipal principal, StartSession command,
                CancellationToken cancellationToken) =>
            {
                var identity = new SessionIdentity(principal.FindFirstValue("sub"), principal.FindFirstValue("email"),
                    principal.FindFirstValue("given_name"), principal.FindFirstValue("family_name"));
                return TypedResults.Ok(await command.HandleAsync(identity, cancellationToken));
            })
            .RequireAuthorization();
        return endpoints;
    }
}
