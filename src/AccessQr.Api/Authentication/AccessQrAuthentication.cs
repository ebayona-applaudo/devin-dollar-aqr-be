using AccessQr.Api.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;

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
        var options = builder.Configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
        if (string.IsNullOrWhiteSpace(options.Authority) || string.IsNullOrWhiteSpace(options.Audience))
            throw new InvalidOperationException("Auth:Authority and Auth:Audience must be configured.");

        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.Authority = options.Authority;
                jwt.Audience = options.Audience;
                jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters.NameClaimType = "email";
                jwt.Events = new JwtBearerEvents
                {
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
                        var code = context.AuthenticateFailure is null && context.Request.Headers.Authorization.Count == 0
                            ? "TOKEN_MISSING"
                            : "INVALID_TOKEN";
                        return ApiErrorMiddleware.WriteErrorAsync(context.HttpContext, StatusCodes.Status401Unauthorized, code);
                    }
                };
            });
    }
}
