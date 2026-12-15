using System.Security.Claims;
using AccessQr.Api.Errors;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Queries;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine;

namespace AccessQr.Api.Configuration;

public static class BuildingEndpoints
{
    private const string UpdatePermission = "CATALOGS:UPDATE_BUILDINGS";
    private const string Path = "/api/v1/buildings";

    public static void MapBuildingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, async (HttpRequest request, IMessageBus bus,
                CancellationToken cancellationToken) =>
            {
                var parameters = new ListParameters(request.Query.Select(pair =>
                    KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));
                var page = parameters.ReadPage(ListBuildingsHandler.SortKeys);
                var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE", "ARCHIVED") ?? "ACTIVE";
                var statuses = parameters.FixedValues("statuses", "ACTIVE", "INACTIVE")
                    .Select(status => status == "ACTIVE" ? BuildingStatus.Active : BuildingStatus.Inactive).ToArray();
                var query = new ListBuildings(page, tab, parameters.Text("code"), parameters.Text("name"),
                    parameters.Text("address"), statuses, parameters.Text("administrator"));
                return TypedResults.Ok(await bus.InvokeAsync<BuildingListResult>(query, cancellationToken));
            })
            .RequireBackofficePermission("CATALOGS:READ_BUILDINGS");
        endpoints.MapGet(Path + "/admin-candidates", SearchAsync).RequireBackofficePermission(UpdatePermission);
        endpoints.MapGet(Path + "/form-settings", SettingsAsync).RequireBackofficePermission(UpdatePermission);
        endpoints.MapPost(Path, CreateAsync).RequireBackofficePermission(UpdatePermission);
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

    private static int Maximum(IConfiguration configuration) =>
        configuration.GetValue("Buildings:MaxAdministratorsPerBuilding", 20);

    private static async Task<IResult> SettingsAsync(BusinessCodeDbContext db, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var next = (await db.Database.SqlQueryRaw<long>("""
            SELECT CASE
                WHEN last_used_value IS NULL OR CONVERT(bigint, current_value) > CONVERT(bigint, last_used_value)
                    THEN CONVERT(bigint, current_value)
                ELSE CONVERT(bigint, last_used_value) + 1 END AS [Value]
            FROM sys.sequences WHERE schema_id = SCHEMA_ID(N'identifiers') AND name = N'Building'
            """).ToListAsync(cancellationToken)).Single();
        return TypedResults.Ok(new
        {
            NextCodePreview = BusinessCodeGenerator.Format(BusinessCodeKind.Building, next),
            MaxAdministrators = Maximum(configuration)
        });
    }

    private static async Task<IResult> SearchAsync(string? search, ICorporateDirectory directory,
        IOptions<DirectoryOptions> options, CancellationToken cancellationToken)
    {
        if (!DirectorySearch.TryNormalize(search, out var query))
            return Error(400, "QUERY_TOO_SHORT");
        var result = await directory.SearchAsync(query, user => EmployeeEmail(user, options.Value) is not null,
            cancellationToken);
        if (result is DirectorySearchResult.Unavailable unavailable)
            return DirectoryError(unavailable.Reason);
        if (result is not DirectorySearchResult.Found found)
            return Error(400, "QUERY_TOO_SHORT");
        var results = found.Users
            .Select(user => new
            {
                DirectoryId = user.Id, Name = user.DisplayName, FirstName = user.GivenName, LastName = user.Surname,
                Email = EmployeeEmail(user, options.Value)
            }).ToArray();
        return TypedResults.Ok(new { Results = results, Total = results.Length });
    }

    private static async Task<IResult> CreateAsync(CreateBuildingRequest request, HttpContext context,
        ICorporateDirectory directory, IOptions<DirectoryOptions> options, IConfiguration configuration,
        GetEffectivePermissions permissions, UserTimeOffset offset, IMessageBus bus, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        var address = request.Address?.Trim() ?? "";
        var fields = new List<ApiFieldError>();
        if (name.Length is 0 or > 100) fields.Add(Invalid("name"));
        if (address.Length is 0 or > 200) fields.Add(Invalid("address"));
        if (request.Status is not ("ACTIVE" or "INACTIVE")) fields.Add(Invalid("status"));
        if (fields.Count != 0) return Error(400, "VALIDATION_ERROR", fields);

        var comparer = StringComparer.OrdinalIgnoreCase;
        var principal = request.PrincipalAdminEmail?.Trim();
        var secondary = request.SecondaryAdminEmails?.Select(email => email?.Trim() ?? "").ToArray() ?? [];
        if (string.IsNullOrEmpty(principal))
            return secondary.Length != 0
                ? Error(409, "BUILDING_HAS_NO_PRINCIPAL_ADMIN")
                : Error(400, "VALIDATION_ERROR", [Invalid("principalAdminEmail")]);
        if (secondary.Contains(principal, comparer)) return Error(409, "USER_ALREADY_PRINCIPAL_FOR_BUILDING");
        if (secondary.Distinct(comparer).Count() != secondary.Length) return Error(409, "DUPLICATE_BUILDING_ADMIN");
        var max = Maximum(configuration);
        if (secondary.Length + 1 > max)
            return Error(400, "VALIDATION_ERROR", message: string.Format(ApiErrorMiddleware.Translate("BUILDING_ADMIN_LIMIT"), max));
        string[] requested = [principal, ..secondary];
        for (var index = 0; index < requested.Length; index++)
            if (!IsEmployeeEmail(requested[index], options.Value))
                return NotFound(index);

        var lookup = await directory.FindByEmailsAsync(requested, cancellationToken);
        if (lookup is DirectoryBatchLookupResult.Unavailable unavailable)
            return DirectoryError(unavailable.Reason);
        var byEmail = ((DirectoryBatchLookupResult.Found)lookup).UsersByEmail;
        var employees = new List<BuildingEmployee>();
        for (var index = 0; index < requested.Length; index++)
        {
            var email = requested[index];
            if (!byEmail.TryGetValue(email, out var found) || !found.HasEmail(email) ||
                EmployeeEmail(found, options.Value) is not { } canonical)
                return NotFound(index);
            if (index != 0 && comparer.Equals(employees[0].Email, canonical))
                return Error(409, "USER_ALREADY_PRINCIPAL_FOR_BUILDING");
            if (employees.Any(employee => comparer.Equals(employee.Email, canonical)))
                return Error(409, "DUPLICATE_BUILDING_ADMIN");
            employees.Add(new BuildingEmployee(canonical, found));
        }
        var actor = await ActorAsync(context, permissions, cancellationToken);
        var result = await bus.InvokeAsync<BuildingListItem>(new CreateBuilding(name, address,
            request.Status == "ACTIVE" ? BuildingStatus.Active : BuildingStatus.Inactive, employees.ToArray(),
            request.SendInvitation, actor.ToString(), context.Connection.RemoteIpAddress?.ToString(),
            context.TraceIdentifier, offset.Hours), cancellationToken);
        return TypedResults.Created($"{Path}/{result.Id}", result);
    }

    private static bool IsEmployeeEmail(string email, DirectoryOptions options) =>
        email.EndsWith("@dollarcity.com", StringComparison.OrdinalIgnoreCase) && options.IsEmployeeEmail(email);

    private static string? EmployeeEmail(DirectoryUser user, DirectoryOptions options) =>
        !user.AccountEnabled ? null :
        user.Mail is { } mail && IsEmployeeEmail(mail, options) ? mail :
        IsEmployeeEmail(user.UserPrincipalName, options) ? user.UserPrincipalName : null;

    private static IResult NotFound(int index)
    {
        const string code = "AD_EMPLOYEE_NOT_FOUND";
        return Error(404, code,
            [new ApiFieldError(index == 0 ? "principalAdminEmail" : "secondaryAdminEmails", ApiErrorMiddleware.Translate(code))]);
    }

    private static IResult DirectoryError(DirectoryUnavailableReason reason) =>
        reason == DirectoryUnavailableReason.Timeout ? Error(504, "AD_TIMEOUT") : Error(502, "AD_SERVICE_UNAVAILABLE");

    private static ApiFieldError Invalid(string field) => new(field, ApiErrorMiddleware.Translate("INVALID_FIELD"));

    private static IResult Error(int status, string code, IReadOnlyList<ApiFieldError>? fields = null, string? message = null) =>
        TypedResults.Json(new ApiError(code, message ?? ApiErrorMiddleware.Translate(code),
            fields?.Count == 1 ? fields[0].Field : null, fields ?? []), statusCode: status);

    public sealed record CreateBuildingRequest(string? Name, string? Address, string? Status,
        string? PrincipalAdminEmail, string?[]? SecondaryAdminEmails, bool SendInvitation);

    private static async Task<Guid> ActorAsync(HttpContext context, GetEffectivePermissions permissions,
        CancellationToken cancellationToken) =>
        (await permissions.HandleAsync(context.User.FindFirstValue("sub"), context.User.FindFirstValue("email"),
            cancellationToken)).UserId;
}
