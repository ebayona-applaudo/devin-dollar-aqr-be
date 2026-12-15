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
                var audiences = context.User.FindAll("aud").Select(claim => claim.Value).ToArray();
                var identity = new SessionIdentity(
                    context.User.FindFirstValue("sub"),
                    context.User.FindFirstValue("email"),
                    context.User.FindFirstValue("given_name"),
                    context.User.FindFirstValue("family_name"),
                    context.User.FindFirstValue("sid"),
                    context.User.FindFirstValue("azp"),
                    audiences,
                    context.User.FindFirstValue("identity_provider"));
                var request = new SessionRequest(
                    ResolveIpAddress(context),
                    context.TraceIdentifier,
                    context.Request.Headers.UserAgent.ToString());
                return TypedResults.Ok(await command.HandleAsync(identity, request, cancellationToken));
            })
            .RequireAuthorization();
        return endpoints;
    }

    private static string? ResolveIpAddress(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null)
            return null;
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
    }
}
