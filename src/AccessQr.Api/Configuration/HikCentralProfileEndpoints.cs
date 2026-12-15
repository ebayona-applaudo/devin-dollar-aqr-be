using System.Security.Claims;
using AccessQr.Api.Errors;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Errors;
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
                var rawPin = request.Query["PinnedProfileId"];
                Guid? pin = null;
                if (rawPin.Count > 0)
                {
                    if (rawPin.Count != 1 || !Guid.TryParse(rawPin[0], out var id))
                        throw ListParameters.Invalid("pinnedProfileId", "pinnedProfileId must be a GUID.");
                    pin = id;
                }
                return TypedResults.Ok(await query.HandleAsync(section, page with { SortBy = page.SortBy ?? "name" },
                    cancellationToken, pin));
            })
            .RequireBackofficePermission("CATALOGS:READ_HIKCENTRAL_PROFILES");

        endpoints.MapPost("/api/v1/hik-central-profiles/sync", SyncAsync)
            .RequireBackofficePermission("CATALOGS:UPDATE_HIKCENTRAL_PROFILES");
        endpoints.MapGet("/api/v1/hik-central-profiles/approver-candidates", SearchApproversAsync)
            .RequireBackofficePermission("CATALOGS:UPDATE_HIKCENTRAL_PROFILES");
        endpoints.MapPut("/api/v1/hik-central-profiles/{profileId:guid}/approvers", SaveApproversAsync)
            .RequireBackofficePermission("CATALOGS:UPDATE_HIKCENTRAL_PROFILES");
    }

    private static Task<IResult> SearchApproversAsync(string? search, ProfileApproverAssignments assignments,
        CancellationToken ct) => ApproverResultAsync(() => assignments.SearchAsync(search, ct));

    private static async Task<IResult> SaveApproversAsync(Guid profileId, SaveProfileApprovers request,
        HttpContext context, GetEffectivePermissions permissions, ProfileApproverAssignments assignments,
        CancellationToken ct)
    {
        var email = context.User.FindFirstValue("email");
        var actor = await permissions.HandleAsync(context.User.FindFirstValue("sub"), email, ct);
        return await ApproverResultAsync(() => assignments.SaveAsync(profileId, request, actor.UserId, email!.Trim(),
            context.Connection.RemoteIpAddress?.ToString(), ct));
    }

    private static async Task<IResult> ApproverResultAsync<T>(Func<Task<T>> operation)
    {
        try { return TypedResults.Ok(await operation()); }
        catch (ProfileApproverValidationException error)
        {
            var message = ApiErrorMiddleware.Translate(error.Code);
            return TypedResults.BadRequest(new ApiError(error.Code, message,
                error.Fields.Length == 1 ? error.Fields[0] : null,
                error.Fields.Select(field => new ApiFieldError(field, message)).ToArray()));
        }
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
