using AccessQr.Audit.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Persistence;
using Wolverine;

namespace AccessQr.Api.History;

public static class LoginHistoryEndpoints
{
    public static void MapLoginHistoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/login-history", async (HttpRequest request, IMessageBus bus,
                CancellationToken cancellationToken) =>
            {
                var parameters = new ListParameters(request.Query.Select(pair =>
                    KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                var page = parameters.ReadPage(ListLoginHistoryHandler.SortKeys);
                var descending = !request.Query.ContainsKey("sortOrder") || page.Descending;
                return TypedResults.Ok(await bus.InvokeAsync<LoginHistoryResult>(
                    new ListLoginHistory(page with { SortBy = "loggedInAt", Descending = descending }),
                    cancellationToken));
            })
            .RequireBackofficePermission("HISTORY:READ_LOGIN_HISTORY", PermissionDenialMessage.LoginHistory);
    }
}
