using System.Security.Claims;
using AccessQr.Api.Errors;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Wolverine;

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

        endpoints.MapPost("/api/v1/hik-central-profiles/sync", SyncAsync)
            .RequireBackofficePermission("CATALOGS:UPDATE_HIKCENTRAL_PROFILES");
    }

    private static async Task SyncAsync(HttpContext context, GetEffectivePermissions permissions, UserTimeOffset offset,
        IMessageBus bus, CancellationToken cancellationToken)
    {
        var email = context.User.FindFirstValue("email");
        var actor = await permissions.HandleAsync(context.User.FindFirstValue("sub"), email, cancellationToken);
        var command = new SyncHikCentralProfiles(HikCentralSyncOrigin.Manual, actor.UserId, email!.Trim(),
            context.Connection.RemoteIpAddress?.ToString(), offset.Hours, context.TraceIdentifier);
        var result = await bus.InvokeAsync<HikCentralProfileSyncOutcome>(command, cancellationToken);
        if (result.Response is { } response)
            await context.Response.WriteAsJsonAsync(response, cancellationToken);
        else
            await ApiErrorMiddleware.WriteErrorAsync(context, result.ErrorCode == HikCentralProfileSyncOutcome.InProgress
                ? StatusCodes.Status409Conflict : StatusCodes.Status502BadGateway, result.ErrorCode);
    }
}
