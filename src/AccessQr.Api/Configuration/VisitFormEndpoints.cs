using System.Security.Claims;
using AccessQr.Api.Errors;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Queries;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Errors;

namespace AccessQr.Api.Configuration;

public static class VisitFormEndpoints
{
    public static void MapVisitFormEndpoints(this IEndpointRouteBuilder endpoints)
    {
        const string route = "/api/v1/visit-form-configuration";
        endpoints.MapGet(route, async (GetVisitFormConfiguration query, CancellationToken cancellationToken) =>
                TypedResults.Ok(await query.HandleAsync(cancellationToken)))
            .RequireBackofficePermission("VISIT_FORM_CONFIGURATION:READ");
        endpoints.MapPut(route, SaveAsync)
            .RequireBackofficePermission("VISIT_FORM_CONFIGURATION:UPDATE");
    }

    private static async Task<IResult> SaveAsync(VisitFormSaveRequest request, HttpContext context,
        GetEffectivePermissions permissions, SaveVisitFormConfiguration command, CancellationToken cancellationToken)
    {
        var actor = await permissions.HandleAsync(context.User.FindFirstValue("sub"),
            context.User.FindFirstValue("email"), cancellationToken);
        var result = await command.HandleAsync(request, actor.UserId, context.Connection.RemoteIpAddress?.ToString(),
            context.TraceIdentifier, cancellationToken);
        if (result.Conflict)
        {
            const string code = SaveVisitFormConfiguration.ConflictCode;
            return TypedResults.Conflict(new ApiError(code, ApiErrorMiddleware.Translate(code), null, []));
        }
        if (result.Value is null)
        {
            const string code = "VALIDATION_ERROR";
            var fields = result.Issues.Select(issue =>
                new ApiFieldError(issue.Field, ApiErrorMiddleware.Translate(issue.Code))).ToArray();
            return TypedResults.BadRequest(new ApiError(code, ApiErrorMiddleware.Translate(code),
                fields.Length == 1 ? fields[0].Field : null, fields));
        }
        return TypedResults.Ok(result.Value);
    }
}
