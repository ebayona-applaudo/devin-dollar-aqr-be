using AccessQr.IdentityAccess.Permissions;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace AccessQr.IntegrationTests;

public sealed class BackofficePermissionInventoryTests
{
    private static readonly Dictionary<(string Method, string Route), string> Exemptions = new()
    {
        [("POST", "/api/v1/auth/session")] = "Authenticated session bootstrap before permissions load.",
        [("POST", "/api/v1/auth/password-reset-requests")] = "Anonymous, neutral recovery request.",
        [("OPTIONS", "/api/v1/auth/password-reset-requests")] = "Keycloak theme CORS preflight.",
        [("GET", "/api/v1/auth/password-links/{value}")] = "Anonymous lookup authorized by possession of the recovery link.",
        [("POST", "/api/v1/auth/password-links/{value}/password")] = "Anonymous password change authorized by a valid recovery link.",
        [("GET", "/api/v1/me/permissions")] = "Authenticated lookup of the caller's own permissions.",
        [("GET", "/api/v1/options/{key}")] = "Fixed-value option lists are not data and are open to any signed-in user of either application.",
        [("*", "/health")] = "Infrastructure readiness check.",
        [("*", "/alive")] = "Infrastructure liveness check."
    };

    [Fact]
    public async Task Every_registered_api_endpoint_declares_a_permission_or_has_an_explicit_exemption()
    {
        await using var app = Program.BuildApplication(
            ["--environment=Production", "--ConnectionStrings:accessqr=Server=localhost;Database=inventory;Integrated Security=true"]);
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).ToArray();

        Assert.NotEmpty(routes);
        var missing = new List<string>();
        foreach (var endpoint in routes)
        {
            if (endpoint is not RouteEndpoint route)
            {
                missing.Add(endpoint.DisplayName ?? "(unnamed endpoint)");
                continue;
            }

            var methods = route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            foreach (var method in methods is { Count: > 0 } ? methods : ["*"])
            {
                var path = "/" + (route.RoutePattern.RawText ?? string.Empty).TrimStart('/');
                if (!Exemptions.ContainsKey((method, path)) &&
                    route.Metadata.GetMetadata<BackofficePermission>() is not { AnyOf.Count: > 0 })
                    missing.Add($"{method} {path}");
            }
        }

        Assert.True(missing.Count == 0, $"Endpoints missing a Backoffice permission: {string.Join(", ", missing)}");
    }
}
