using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AccessQr.IdentityAccess.Permissions;

public sealed class BackofficePermission
{
    internal BackofficePermission(string[] anyOf, string? denialMessage)
    {
        AnyOf = Array.AsReadOnly(anyOf);
        DenialMessage = denialMessage;
    }

    public IReadOnlyList<string> AnyOf { get; }
    public string? DenialMessage { get; }
}

public static class BackofficePermissionExtensions
{
    public static RouteHandlerBuilder RequireBackofficePermission(this RouteHandlerBuilder endpoint,
        string permission, string? denialMessage = null) =>
        endpoint.RequireBackofficePermission([permission], denialMessage);

    public static RouteHandlerBuilder RequireBackofficePermission(this RouteHandlerBuilder endpoint,
        IEnumerable<string> anyOf, string? denialMessage = null)
    {
        var permissions = anyOf.ToArray();
        if (permissions.Length == 0 || permissions.Any(permission => !IsPermissionCode(permission)))
            throw new ArgumentException("Declare at least one permission in MODULE:ACTION format.", nameof(anyOf));

        return endpoint.WithMetadata(new BackofficePermission(permissions, denialMessage)).RequireAuthorization();
    }

    private static bool IsPermissionCode(string value) =>
        value.Split(':') is [var module, var action] &&
        !string.IsNullOrWhiteSpace(module) && !string.IsNullOrWhiteSpace(action);
}
