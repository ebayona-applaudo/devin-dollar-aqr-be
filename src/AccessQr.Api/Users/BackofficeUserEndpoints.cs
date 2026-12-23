using System.Globalization;
using System.Threading.RateLimiting;
using AccessQr.Api.Errors;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.Users;

public static class BackofficeUserEndpoints
{
    private const string CreatePermission = "USERS_ADMINISTRATION:CREATE";
    private const string SearchRateLimit = "backoffice-directory-search";

    public static void AddDirectorySearchRateLimit(this IServiceCollection services)
    {
        services.AddOptions<DirectoryOptions>()
            .Validate(options => options.SearchRateLimitPerMinute > 0, "Directory search rate limit must be positive.")
            .ValidateOnStart();
        services.AddRateLimiter(options => options.AddPolicy<Guid, DirectorySearchRateLimit>(SearchRateLimit));
    }

    public static void MapBackofficeUserEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/internal-users/search", SearchAsync)
            .RequireBackofficePermission(CreatePermission)
            .RequireRateLimiting(SearchRateLimit);
        endpoints.MapPost("/api/v1/users", CreateAsync)
            .RequireBackofficePermission(CreatePermission);
    }

    private static async Task<IResult> CreateAsync(CreateBackofficeUserRequest request, HttpContext context,
        RegisterBackofficeUser registration, CancellationToken cancellationToken)
    {
        try
        {
            var actor = context.Features.Get<EffectivePermissions>()!;
            var user = await registration.ExecuteAsync(request, actor.UserId,
                context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier, cancellationToken);
            return TypedResults.Json(user, statusCode: StatusCodes.Status201Created);
        }
        catch (UserRegistrationException exception)
        {
            var status = exception.Code switch
            {
                "AD_SERVICE_UNAVAILABLE" => StatusCodes.Status502BadGateway,
                "AD_TIMEOUT" => StatusCodes.Status504GatewayTimeout,
                "EMAIL_ALREADY_EXISTS" => StatusCodes.Status409Conflict,
                _ => throw new InvalidOperationException("Unexpected user registration error.", exception)
            };
            return Error(status, exception.Code);
        }
    }

    private static async Task<IResult> SearchAsync(string? search, string? excludeIds, ICorporateDirectory directory,
        IOptions<DirectoryOptions> options, CancellationToken cancellationToken)
    {
        if (!DirectorySearch.TryNormalize(search, out var query))
            return Error(StatusCodes.Status400BadRequest, "QUERY_TOO_SHORT");

        var response = await directory.SearchAsync(query, cancellationToken);
        if (response is DirectorySearchResult.QueryTooShort)
            return Error(StatusCodes.Status400BadRequest, "QUERY_TOO_SHORT");
        if (response is not DirectorySearchResult.Found found)
            throw new ServiceUnavailableException("DIRECTORY_UNAVAILABLE");

        var excluded = (excludeIds ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = DirectorySearch.Order(found.Users.Where(user =>
                user.AccountEnabled && options.Value.IsEmployeeEmail(user.Mail ?? user.UserPrincipalName) &&
                !excluded.Contains(user.Id)))
            .Select(user => new
            {
                UserId = user.Id,
                Name = user.DisplayName,
                Email = user.Mail ?? user.UserPrincipalName,
                FirstName = user.GivenName ?? "",
                LastName = user.Surname ?? "",
                user.Department
            })
            .ToArray();
        return TypedResults.Ok(new { Results = results, Total = results.Length });
    }

    private static IResult Error(int status, string code) =>
        TypedResults.Json(new ApiError(code, ApiErrorMiddleware.Translate(code), null, []), statusCode: status);

    private sealed class DirectorySearchRateLimit(IOptions<DirectoryOptions> options) : IRateLimiterPolicy<Guid>
    {
        public RateLimitPartition<Guid> GetPartition(HttpContext context) =>
            RateLimitPartition.GetFixedWindowLimiter(context.Features.Get<EffectivePermissions>()!.UserId, _ => new()
            {
                PermitLimit = options.Value.SearchRateLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => (context, _) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                context.HttpContext.Response.Headers.RetryAfter =
                    Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return new ValueTask(ApiErrorMiddleware.WriteErrorAsync(
                context.HttpContext, StatusCodes.Status429TooManyRequests, "RATE_LIMITED"));
        };
    }
}
