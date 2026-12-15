using System.Security.Claims;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Persistence;
using FluentValidation;
using FluentValidation.Results;
using Wolverine;

namespace AccessQr.Api.Configuration;

public static class BuildingEndpoints
{
    private const string UpdatePermission = "CATALOGS:UPDATE_BUILDINGS";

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
        endpoints.MapPatch("/api/v1/buildings/{id:guid}/status/{status}", async (Guid id, string status,
                HttpContext context, GetEffectivePermissions permissions, ChangeBuildingStatus command,
                CancellationToken cancellationToken) =>
            {
                var target = status switch
                {
                    "ACTIVE" => BuildingStatus.Active,
                    "INACTIVE" => BuildingStatus.Inactive,
                    _ => throw new ValidationException([new ValidationFailure(nameof(status), status)])
                };
                var actor = await ActorAsync(context, permissions, cancellationToken);
                return TypedResults.Ok(await command.ChangeStatusAsync(id, target, actor,
                    context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier, cancellationToken));
            })
            .RequireBackofficePermission(UpdatePermission);
        endpoints.MapPatch("/api/v1/buildings/{id:guid}/unarchive", async (Guid id, HttpContext context,
                GetEffectivePermissions permissions, ChangeBuildingStatus command,
                CancellationToken cancellationToken) =>
            {
                var actor = await ActorAsync(context, permissions, cancellationToken);
                return TypedResults.Ok(await command.UnarchiveAsync(id, actor,
                    context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier, cancellationToken));
            })
            .RequireBackofficePermission(UpdatePermission);
    }

    private static async Task<Guid> ActorAsync(HttpContext context, GetEffectivePermissions permissions,
        CancellationToken cancellationToken) =>
        (await permissions.HandleAsync(context.User.FindFirstValue("sub"), context.User.FindFirstValue("email"),
            cancellationToken)).UserId;
}
