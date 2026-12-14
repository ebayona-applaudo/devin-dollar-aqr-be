using AccessQr.SharedKernel.Audit;
using Microsoft.Extensions.Options;

namespace AccessQr.IdentityAccess.Domain;

public sealed class LoginPlatformOptions
{
    public Dictionary<string, string> ClientPlatforms { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["accessqr-backoffice"] = LoginPlatforms.BackOffice,
        ["accessqr-webapp"] = LoginPlatforms.WebApp
    };
}

public sealed class LoginPlatformResolver(IOptions<LoginPlatformOptions> options)
{
    private readonly Dictionary<string, string> _clientPlatforms = BuildMap(options.Value.ClientPlatforms);

    public string ResolvePlatform(string? authorizedParty, IEnumerable<string>? audiences)
    {
        if (!string.IsNullOrWhiteSpace(authorizedParty)
            && _clientPlatforms.TryGetValue(authorizedParty.Trim(), out var fromAzp))
            return fromAzp;

        if (audiences is not null)
        {
            foreach (var audience in audiences)
            {
                if (!string.IsNullOrWhiteSpace(audience)
                    && _clientPlatforms.TryGetValue(audience.Trim(), out var fromAud))
                    return fromAud;
            }
        }

        return LoginPlatforms.BackOffice;
    }

    public static string ResolveAuthenticationMethod(string? identityProvider) =>
        string.IsNullOrWhiteSpace(identityProvider)
            ? AuthenticationMethods.ExternalCredentials
            : AuthenticationMethods.SsoAd;

    private static Dictionary<string, string> BuildMap(Dictionary<string, string>? configured)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (configured is { Count: > 0 })
        {
            foreach (var (clientId, platform) in configured)
            {
                if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(platform))
                    map[clientId.Trim()] = platform.Trim();
            }
        }

        if (map.Count == 0)
        {
            map["accessqr-backoffice"] = LoginPlatforms.BackOffice;
            map["accessqr-webapp"] = LoginPlatforms.WebApp;
        }

        return map;
    }
}
