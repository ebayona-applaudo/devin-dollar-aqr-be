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
        endpoints.MapPost("/api/v1/auth/session", async (HttpContext context, StartSession command,
                CancellationToken cancellationToken) =>
            {
                var identity = new SessionIdentity(context.User.FindFirstValue("sub"), context.User.FindFirstValue("email"),
                    context.User.FindFirstValue("given_name"), context.User.FindFirstValue("family_name"));
                var request = new SessionRequest(context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier);
                return TypedResults.Ok(await command.HandleAsync(identity, request, cancellationToken));
            })
            .RequireAuthorization();
        return endpoints;
    }
}
