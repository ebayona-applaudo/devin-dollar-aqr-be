using AccessQr.Audit.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Wolverine;

namespace AccessQr.Api.History;

public static class LoginHistoryEndpoints
{
    public static void MapLoginHistoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var history = endpoints.MapGroup("/api/v1/login-history");
        history.MapGet("", async (HttpRequest request, IMessageBus bus, UserTimeOffset offset, IOptionListRegistry options,
                CancellationToken cancellationToken) =>
            {
                var parameters = Parameters(request);
                var page = parameters.ReadPage(ListLoginHistoryHandler.SortKeys);
                if (page.SortBy is null || page.SortBy.Equals("loggedInAt", StringComparison.OrdinalIgnoreCase))
                    page = page with { SortBy = "loggedInAt", Descending = !request.Query.ContainsKey("sortOrder") || page.Descending };
                var range = ListQuery.ToUtcRange(offset, parameters.DateRange("loggedInFrom", "loggedInTo"),
                    "loggedInFrom", "loggedInTo");
                var platforms = await parameters.FixedValuesAsync("platforms", options, "login-platforms", cancellationToken);
                return TypedResults.Ok(await bus.InvokeAsync<LoginHistoryResult>(
                    new ListLoginHistory(page, parameters.Text("user"), ReadUserIds(request), parameters.Text("role"),
                        platforms.Select(LoginHistoryPlatforms.FromCode).ToArray(), range.From, range.To, parameters.Text("ip")),
                    cancellationToken));
            })
            .RequireBackofficePermission("HISTORY:READ_LOGIN_HISTORY", PermissionDenialMessage.LoginHistory);

        history.MapGet("/user-options", async (HttpRequest request, IMessageBus bus, CancellationToken cancellationToken) =>
            {
                var query = Parameters(request).Text("query")?.Trim();
                var ids = ReadUserIds(request);
                if (query is not null ? query.Length < 2 : ids.Length == 0)
                    throw ListParameters.Invalid("query", "query must be at least 2 characters.");
                return TypedResults.Ok(await bus.InvokeAsync<LoginHistoryUserOption[]>(
                    new LoginHistoryUserOptions(query, ids), cancellationToken));
            })
            .RequireBackofficePermission("HISTORY:READ_LOGIN_HISTORY", PermissionDenialMessage.LoginHistory);

        history.MapGet("/role-options", async (IMessageBus bus, CancellationToken cancellationToken) =>
                TypedResults.Ok(await bus.InvokeAsync<string[]>(new LoginHistoryRoleOptions(), cancellationToken)))
            .RequireBackofficePermission("HISTORY:READ_LOGIN_HISTORY", PermissionDenialMessage.LoginHistory);
    }

    private static ListParameters Parameters(HttpRequest request) => new(request.Query.Select(pair =>
        KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));

    private static Guid[] ReadUserIds(HttpRequest request) => request.Query["userIds"]
        .Select(value => Guid.TryParse(value, out var id) ? id
            : throw ListParameters.Invalid("userIds", "userIds must contain valid user ids."))
        .Distinct().ToArray();
}
