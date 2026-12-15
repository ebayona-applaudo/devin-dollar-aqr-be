using System.Security.Claims;
using AccessQr.Api.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.Authentication;

public sealed class AuthOptions
{
    public const string Section = "Auth";

    public string Authority { get; init; } = string.Empty;
    public string Audience { get; init; } = string.Empty;
    public bool RequireHttpsMetadata { get; init; } = true;
}

public static class AccessQrAuthentication
{
    public static void AddAccessQrAuthentication(this WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<AuthOptions>()
            .BindConfiguration(AuthOptions.Section)
            .Validate(auth => !string.IsNullOrWhiteSpace(auth.Authority) && !string.IsNullOrWhiteSpace(auth.Audience),
                "Auth:Authority and Auth:Audience must be configured.")
            .ValidateOnStart();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>>((jwt, auth) => Configure(jwt, auth.Value));
    }

    private static void Configure(JwtBearerOptions jwt, AuthOptions options)
    {
        jwt.Authority = options.Authority;
        jwt.Audience = options.Audience;
        jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
        jwt.MapInboundClaims = false;
        jwt.TokenValidationParameters.NameClaimType = "email";
        jwt.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
        jwt.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var principal = context.Principal!;
                if (principal.FindFirstValue("azp") == "accessqr-webapp"
                    && !principal.HasClaim(claim => claim.Type == "identity_provider")
                    && !principal.HasClaim(claim => claim.Type == "mfa_verified"
                        && claim.ValueType == ClaimValueTypes.Boolean
                        && bool.TryParse(claim.Value, out var verified) && verified))
                {
                    context.Fail(new MfaRequiredException());
                }
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(AccessQrAuthentication))
                    .LogWarning("Token validation failed for request {TraceId} from {IpAddress}: {ErrorType} {ErrorMessage}",
                        context.HttpContext.TraceIdentifier, context.HttpContext.Connection.RemoteIpAddress,
                        context.Exception.GetType().Name, context.Exception.Message);
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                context.HandleResponse();
                var missing = context.AuthenticateFailure is null && context.Request.Headers.Authorization.Count == 0;
                var mfaRequired = context.AuthenticateFailure is MfaRequiredException;
                context.Response.Headers.WWWAuthenticate = missing || mfaRequired ? "Bearer" : "Bearer error=\"invalid_token\"";
                return ApiErrorMiddleware.WriteErrorAsync(context.HttpContext, StatusCodes.Status401Unauthorized,
                    missing ? "TOKEN_MISSING" : mfaRequired ? "MFA_REQUIRED" : "INVALID_TOKEN");
            }
        };
    }

    private sealed class MfaRequiredException : Exception;
}
