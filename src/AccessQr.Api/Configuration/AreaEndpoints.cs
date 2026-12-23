using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;

namespace AccessQr.Api.Configuration;

public static class AreaEndpoints
{
    public static void MapAreaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/areas", async (string? nameFilter, ListAreas query,
                CancellationToken cancellationToken) =>
            TypedResults.Ok(new { areas = await query.HandleAsync(nameFilter, cancellationToken) }))
            .RequireBackofficePermission("CATALOGS:READ_HIKCENTRAL_PROFILES");
    }
}
