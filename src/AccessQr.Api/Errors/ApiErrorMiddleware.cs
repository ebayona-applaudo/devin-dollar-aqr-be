using System.Globalization;
using System.Resources;
using System.Text.Json;
using AccessQr.SharedKernel.Errors;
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
                await WriteErrorAsync(context, context.Response.StatusCode);
        }
        catch (Exception exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var status = exception switch
            {
                ValidationException or JsonException => StatusCodes.Status400BadRequest,
                BadHttpRequestException badRequest => badRequest.StatusCode,
                ResourceNotFoundException => StatusCodes.Status404NotFound,
                StateConflictException => StatusCodes.Status409Conflict,
                ForbiddenException => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status500InternalServerError
            };
            if (status == StatusCodes.Status500InternalServerError)
                logger.LogError("Unhandled {ExceptionType} for request {TraceId}.",
                    exception.GetType().FullName, context.TraceIdentifier);

            context.Response.Clear();
            await WriteErrorAsync(context, status, exception as ValidationException);
        }
    }

    private static Task WriteErrorAsync(HttpContext context, int status, ValidationException? validation = null)
    {
        var code = status switch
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
            .Select(failure => JsonNamingPolicy.CamelCase.ConvertName(failure.PropertyName))
            .Distinct(StringComparer.Ordinal)
            .Select(field => new ApiFieldError(field, Translate("INVALID_FIELD")))
            .ToArray() ?? [];
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(
            new ApiError(code, Translate(code), fields.Length == 1 ? fields[0].Field : null, fields),
            cancellationToken: context.RequestAborted);
    }

    private static string Translate(string code) =>
        Messages.GetString(code, CultureInfo.CurrentUICulture) ?? code;
}
