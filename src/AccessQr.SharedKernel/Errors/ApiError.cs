namespace AccessQr.SharedKernel.Errors;

public sealed record ApiError(string Error, string Message, string? Field, IReadOnlyList<ApiFieldError> Fields);
public sealed record ApiFieldError(string Field, string Message);

public abstract class ApiException : Exception;

public sealed class ResourceNotFoundException(string? code = null) : ApiException
{
    public string? Code { get; } = code;
}
public sealed class InvalidTransitionException : ApiException;
public sealed class StateConflictException(string? code = null) : ApiException
{
    public string? Code { get; } = code;
}
public sealed class ForbiddenException : ApiException;
public sealed class UnauthenticatedException : ApiException;
public sealed class ServiceUnavailableException(string code) : ApiException
{
    public string Code { get; } = code;
}
public sealed class ExportTooLargeException : ApiException;
public sealed class ExportTimeoutException : ApiException;
