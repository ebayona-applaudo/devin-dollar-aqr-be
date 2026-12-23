using System.Globalization;
using System.Resources;
using System.Text.Json;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using FluentValidation;

namespace AccessQr.Api.Errors;

public sealed class ApiErrorMiddleware(RequestDelegate next, ILogger<ApiErrorMiddleware> logger)
{
    private static readonly ResourceManager Messages = new("AccessQr.Api.Errors.ErrorMessages", typeof(ApiErrorMiddleware).Assembly);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
            if (context.Response.StatusCode >= 400 && !context.Response.HasStarted
                && context.Response.ContentLength is null && context.Response.ContentType is null)
                await WriteErrorAsync(context, context.Response.StatusCode, null);
        }
        catch (Exception exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var (status, code) = exception switch
            {
                ValidationException or JsonException => (StatusCodes.Status400BadRequest, null),
                BadHttpRequestException badRequest => (badRequest.StatusCode, null),
                UnauthenticatedException => (StatusCodes.Status401Unauthorized, null),
                ResourceNotFoundException notFound => (StatusCodes.Status404NotFound, notFound.Code),
                InvalidTransitionException => (StatusCodes.Status400BadRequest, "INVALID_TRANSITION"),
                StateConflictException conflict => (StatusCodes.Status409Conflict, conflict.Code),
                ForbiddenException or BackofficePermissionDeniedException => (StatusCodes.Status403Forbidden, null),
                ExportTooLargeException => (StatusCodes.Status422UnprocessableEntity, "EXPORT_TOO_LARGE"),
                ExportTimeoutException => (StatusCodes.Status504GatewayTimeout, "EXPORT_TIMEOUT"),
                ServiceUnavailableException unavailable => (StatusCodes.Status503ServiceUnavailable, unavailable.Code),
                _ => (StatusCodes.Status500InternalServerError, (string?)null)
            };
            if (status == StatusCodes.Status500InternalServerError)
                logger.LogError("Unhandled {ExceptionType} for request {TraceId}.",
                    exception.GetType().FullName, context.TraceIdentifier);

            context.Response.Clear();
            await WriteErrorAsync(context, status, code, exception as ValidationException,
                (exception as BackofficePermissionDeniedException)?.Message);
        }
    }

    public static Task WriteErrorAsync(HttpContext context, int status, string? code,
        ValidationException? validation = null, string? message = null)
    {
        code ??= status switch
        {
            400 => "VALIDATION_ERROR",
            401 => "UNAUTHENTICATED",
            403 => "FORBIDDEN",
            404 => "NOT_FOUND",
            409 => "CONFLICT",
            >= 500 => "INTERNAL_ERROR",
            _ => "REQUEST_ERROR"
        };
        var fields = validation?.Errors
            .Where(failure => !string.IsNullOrWhiteSpace(failure.PropertyName))
            .Select(failure => new ApiFieldError(JsonNamingPolicy.CamelCase.ConvertName(failure.PropertyName),
                validation is ListValidationException ? failure.ErrorMessage : Translate("INVALID_FIELD")))
            .DistinctBy(field => field.Field, StringComparer.Ordinal)
            .ToArray() ?? [];
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(
            new ApiError(code, message ?? (validation is ListValidationException ? fields.FirstOrDefault()?.Message : null)
                ?? Translate(code), fields.Length == 1 ? fields[0].Field : null, fields),
            cancellationToken: context.RequestAborted);
    }

    internal static string Translate(string code) =>
        Messages.GetString(code, CultureInfo.CurrentUICulture) ?? code;
}
