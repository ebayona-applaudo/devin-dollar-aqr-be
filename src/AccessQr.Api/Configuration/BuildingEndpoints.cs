using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Persistence;
using Wolverine;

namespace AccessQr.Api.Configuration;

public static class BuildingEndpoints
{
    public static void MapBuildingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/buildings", async (HttpRequest request, IMessageBus bus,
                CancellationToken cancellationToken) =>
            {
                var parameters = new ListParameters(request.Query.Select(pair =>
                    KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                var page = parameters.ReadPage(ListBuildingsHandler.SortKeys);
                var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE", "ARCHIVED") ?? "ACTIVE";
                var statuses = parameters.FixedValues("statuses", "ACTIVE", "INACTIVE")
                    .Select(status => status == "ACTIVE" ? BuildingStatus.Active : BuildingStatus.Inactive).ToArray();
                var query = new ListBuildings(page, tab, parameters.Text("code"), parameters.Text("name"),
                    parameters.Text("address"), statuses);
                return TypedResults.Ok(await bus.InvokeAsync<BuildingListResult>(query, cancellationToken));
            })
            .RequireBackofficePermission("CATALOGS:READ_BUILDINGS");
    }
}
