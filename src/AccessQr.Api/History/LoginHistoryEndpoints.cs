using AccessQr.Api.Errors;
using AccessQr.Audit.Persistence;
using AccessQr.Audit.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Wolverine;

namespace AccessQr.Api.History;

public static class LoginHistoryEndpoints
{
    private const string ReadPermission = "HISTORY:READ_LOGIN_HISTORY";
    private static readonly CsvExport<LoginHistoryItem> Export = new("HistorialInicioSesion", null,
    [
        new("Usuario (Código)", row => string.IsNullOrEmpty(row.UserCode) ? row.Email : row.UserCode),
        new("Usuario (Nombre)", row => row.UserName),
        new("Roles", row => string.Join("; ", row.Roles)),
        new("Plataforma", row => LoginHistoryPlatforms.FromCode(row.Platform)),
        new("Última sesión", row => row.LoggedInAt),
        new("IP de origen", row => string.IsNullOrWhiteSpace(row.IpAddress) ? "unknown" : row.IpAddress)
    ])
    {
        AuditAction = "LOGIN_HISTORY_CSV_EXPORT",
        AuditFailures = true,
        AuditParameterNames = ["sortBy", "sortOrder", "user", "userIds", "role", "platforms", "loggedInFrom", "loggedInTo", "ip"]
    };

    public static void MapLoginHistoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var history = endpoints.MapGroup("/api/v1/login-history");
        history.MapGet("", async (HttpRequest request, IMessageBus bus, UserTimeOffset offset, IOptionListRegistry options,
                CancellationToken cancellationToken) =>
            {
                return TypedResults.Ok(await bus.InvokeAsync<LoginHistoryResult>(
                    await ReadAsync(request, offset, options, export: false, cancellationToken),
                    cancellationToken));
            })
            .RequireBackofficePermission(ReadPermission, PermissionDenialMessage.LoginHistory);

        history.MapGet("/export", ExportAsync)
            .RequireBackofficePermission(ReadPermission, PermissionDenialMessage.LoginHistory);

        history.MapGet("/user-options", async (HttpRequest request, IMessageBus bus, CancellationToken cancellationToken) =>
            {
                var query = Parameters(request).Text("query")?.Trim();
                var ids = ReadUserIds(request);
                if (query is not null ? query.Length < 2 : ids.Length == 0)
                    throw ListParameters.Invalid("query", "query must be at least 2 characters.");
                return TypedResults.Ok(await bus.InvokeAsync<LoginHistoryUserOption[]>(
                    new LoginHistoryUserOptions(query, ids), cancellationToken));
            })
            .RequireBackofficePermission(ReadPermission, PermissionDenialMessage.LoginHistory);

        history.MapGet("/role-options", async (IMessageBus bus, CancellationToken cancellationToken) =>
                TypedResults.Ok(await bus.InvokeAsync<string[]>(new LoginHistoryRoleOptions(), cancellationToken)))
            .RequireBackofficePermission(ReadPermission, PermissionDenialMessage.LoginHistory);
    }

    private static async Task<IResult> ExportAsync(HttpContext context, CsvExporter exporter, AuditDbContext db,
        UserTimeOffset offset, IOptionListRegistry options, ILoginHistoryUserLookup users,
        ILoginHistoryRoleNames roleNames, CancellationToken cancellationToken)
    {
        try
        {
            return await exporter.ExportAsync(context, db, async token =>
            {
                var query = await ReadAsync(context.Request, offset, options, export: true, token);
                return await ListLoginHistoryHandler.PrepareExportAsync(query, db, users, roleNames, token);
            }, Export, cancellationToken);
        }
        catch (ExportTooLargeException)
        {
            return Results.Json(new ApiError("EXPORT_TOO_LARGE",
                ApiErrorMiddleware.Translate("LOGIN_HISTORY_EXPORT_TOO_LARGE"), null, []),
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    private static async Task<ListLoginHistory> ReadAsync(HttpRequest request, UserTimeOffset offset,
        IOptionListRegistry options, bool export, CancellationToken cancellationToken)
    {
        var parameters = Parameters(request);
        var page = export ? parameters.ReadSort(ListLoginHistoryHandler.SortKeys)
            : parameters.ReadPage(ListLoginHistoryHandler.SortKeys);
        if (page.SortBy is null || page.SortBy.Equals("loggedInAt", StringComparison.OrdinalIgnoreCase))
            page = page with { SortBy = "loggedInAt", Descending = !request.Query.ContainsKey("sortOrder") || page.Descending };
        var range = ListQuery.ToUtcRange(offset, parameters.DateRange("loggedInFrom", "loggedInTo"),
            "loggedInFrom", "loggedInTo");
        var platforms = await parameters.FixedValuesAsync("platforms", options, "login-platforms", cancellationToken);
        return new ListLoginHistory(page, parameters.Text("user"), ReadUserIds(request), parameters.Text("role"),
            platforms.Select(LoginHistoryPlatforms.FromCode).ToArray(), range.From, range.To, parameters.Text("ip"));
    }

    private static ListParameters Parameters(HttpRequest request) => new(request.Query.Select(pair =>
        KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));

    private static Guid[] ReadUserIds(HttpRequest request) => request.Query["userIds"]
        .Select(value => Guid.TryParse(value, out var id) ? id
            : throw ListParameters.Invalid("userIds", "userIds must contain valid user ids."))
        .Distinct().ToArray();
}
