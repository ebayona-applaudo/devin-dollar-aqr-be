using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using AccessQr.Api.Errors;
using AccessQr.IdentityAccess.Commands;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Wolverine;

namespace AccessQr.Api.Authentication;

public static class PasswordLinkEndpoints
{
    public const string Prefix = "/api/v1/auth/password-links";
    public const string RecoveryCors = "keycloak-password-recovery";
    private const string ResetRequests = "/api/v1/auth/password-reset-requests";
    private const string ResetRateLimit = "password-reset-ip";

    public static void AddPasswordResetRateLimit(this IServiceCollection services)
    {
        services.AddRateLimiter();
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<PasswordLinkOptions>>((limiter, reset) =>
        {
            limiter.AddPolicy(ResetRateLimit, context =>
            {
                var ip = context.Connection.RemoteIpAddress;
                if (ip is { IsIPv4MappedToIPv6: true })
                    ip = ip.MapToIPv4();
                return RateLimitPartition.GetFixedWindowLimiter(ip?.ToString() ?? "unknown", _ => new()
                {
                    PermitLimit = reset.Value.MaxResetRequestsPerIp,
                    Window = reset.Value.ResetIpWindow,
                    QueueLimit = 0
                });
            });
            limiter.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return new ValueTask(ApiErrorMiddleware.WriteErrorAsync(
                    context.HttpContext, StatusCodes.Status429TooManyRequests, "RATE_LIMIT_EXCEEDED"));
            };
        });
    }

    public static void MapPasswordLinkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ResetRequests, async (ResetBody body, IMessageBus bus, UserTimeOffset offset, HttpContext context) =>
        {
            var email = body.Email?.Trim();
            if (string.IsNullOrEmpty(email) || email.Length > 256 || !new EmailAddressAttribute().IsValid(email)
                || email.Any(char.IsWhiteSpace) || !MailAddress.TryCreate(email, out var address)
                || address.Address != email || !address.Host.Contains('.'))
            {
                await ApiErrorMiddleware.WriteErrorAsync(context, 400, "VALIDATION_ERROR");
                return;
            }
            await bus.PublishAsync(new RequestPasswordReset(email, offset.Hours, context.TraceIdentifier));
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        }).AllowAnonymous().RequireCors(RecoveryCors).RequireRateLimiting(ResetRateLimit);
        endpoints.MapMethods(ResetRequests, [HttpMethods.Options], () => Results.NoContent())
            .AllowAnonymous().RequireCors(RecoveryCors);

        var links = endpoints.MapGroup(Prefix).AllowAnonymous();
        links.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
            return await next(context);
        });
        links.MapGet("/{value}", async (string value, PasswordLinks service, CancellationToken ct) =>
        {
            var link = await service.GetAsync(value, ct);
            return link.Purpose is null ? Results.Ok(new { link.State }) : Results.Ok(link);
        });
        links.MapPost("/{value}/password", async (string value, PasswordLinks service, HttpContext context,
            UserTimeOffset offset) =>
        {
            ChangeBody? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<ChangeBody>(context.RequestAborted);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                body = null;
            }
            var request = new PasswordChangeRequestInfo(context.Connection.RemoteIpAddress?.ToString(),
                AccessQr.SharedKernel.Audit.LoginUserAgents.Normalize(context.Request.Headers.UserAgent),
                offset.Hours, context.TraceIdentifier);
            var result = await service.ChangeAsync(value, body?.NewPassword, body?.ConfirmPassword,
                request, CancellationToken.None);
            if (result.Error is null)
            {
                await context.Response.WriteAsJsonAsync(new { result.Purpose, result.Email }, context.RequestAborted);
                return;
            }

            var status = result.Error switch
            {
                "LINK_INVALID" => StatusCodes.Status404NotFound,
                "LINK_USED" or "LINK_EXPIRED" => StatusCodes.Status410Gone,
                "ACCOUNT_LOCKED" => StatusCodes.Status423Locked,
                _ => StatusCodes.Status400BadRequest
            };
            await ApiErrorMiddleware.WriteErrorAsync(context, status, result.Error);
        }).WithMetadata(new RequestSizeLimitAttribute(16384));
    }

    public sealed record ResetBody(string? Email);

    private sealed class ChangeBody
    {
        [JsonPropertyName("newPassword")]
        public string? NewPassword { get; init; }

        [JsonPropertyName("confirmPassword")]
        public string? ConfirmPassword { get; init; }
    }
}
