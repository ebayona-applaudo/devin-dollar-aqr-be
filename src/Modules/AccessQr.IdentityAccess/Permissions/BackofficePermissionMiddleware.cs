using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AccessQr.IdentityAccess.Permissions;

public sealed class BackofficePermissionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint ||
            endpoint.Metadata.GetMetadata<BackofficePermission>() is not { } permission)
        {
            await next(context);
            return;
        }

        var cancellationToken = context.RequestAborted;
        var query = context.RequestServices.GetRequiredService<GetEffectivePermissions>();
        var snapshot = await query.HandleAsync(context.User.FindFirstValue("sub"),
            context.User.FindFirstValue("email"), cancellationToken);
        if (permission.AnyOf.Any(required => snapshot.Permissions.Contains(required, StringComparer.Ordinal)))
        {
            context.Features.Set(snapshot);
            await next(context);
            return;
        }

        var db = context.RequestServices.GetRequiredService<IdentityAccessDbContext>();
        var audit = context.RequestServices.GetRequiredService<IAuditWriter>();
        var details = JsonSerializer.Serialize(new
        {
            platform = "BackOffice",
            method = context.Request.Method,
            route = endpoint.RoutePattern.RawText ?? context.Request.Path.Value,
            permissions = permission.AnyOf
        });
        audit.Append(db, new AuditChange(snapshot.UserId.ToString(), "ACCESS_DENIED", "BackofficeEndpoint",
            snapshot.UserId.ToString(), null, details, context.Connection.RemoteIpAddress?.ToString(),
            context.TraceIdentifier));
        await db.SaveChangesAsync(cancellationToken);

        var message = permission.DenialMessage is { } custom
            ? PermissionDenialMessage.Custom(custom, CultureInfo.CurrentUICulture)
            : await DefaultDenialMessageAsync(db, permission.AnyOf[0], cancellationToken);
        throw new BackofficePermissionDeniedException(message);
    }

    private static async Task<string> DefaultDenialMessageAsync(IdentityAccessDbContext db, string permission,
        CancellationToken cancellationToken)
    {
        var culture = CultureInfo.CurrentUICulture;
        var parts = permission.Split(':');
        var label = PermissionDenialMessage.TranslatedLabel(permission, culture)
            ?? await db.Permissions.AsNoTracking()
                .Where(entry => entry.Module.Code == parts[0] && entry.Action == parts[1])
                .Select(entry => entry.Label)
                .SingleAsync(cancellationToken);
        return PermissionDenialMessage.Format(label, culture);
    }
}

public sealed class BackofficePermissionDeniedException(string message) : ApiException
{
    public override string Message => message;
}
