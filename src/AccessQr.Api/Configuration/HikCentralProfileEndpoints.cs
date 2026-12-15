using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Persistence;

namespace AccessQr.Api.Configuration;

public static class HikCentralProfileEndpoints
{
    public static void MapHikCentralProfileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/hik-central-profiles", async (HttpRequest request,
                ListHikCentralProfiles query, CancellationToken cancellationToken) =>
            {
                var parameters = new ListParameters(request.Query.Select(pair =>
                    KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                var section = parameters.FixedValue("section", ListHikCentralProfiles.WithoutMain,
                    ListHikCentralProfiles.WithMain, ListHikCentralProfiles.NoApproverRequired)
                    ?? throw ListParameters.Invalid("section", "section is required.");
                var page = parameters.ReadPage(ListHikCentralProfiles.SortKeys);
                return TypedResults.Ok(await query.HandleAsync(section, page with { SortBy = page.SortBy ?? "name" },
                    cancellationToken));
            })
            .RequireBackofficePermission("CATALOGS:READ_HIKCENTRAL_PROFILES");
    }
}
