namespace AccessQr.SharedKernel.Errors;

public sealed record ApiError(string Error, string Message, string? Field, IReadOnlyList<ApiFieldError> Fields);
public sealed record ApiFieldError(string Field, string Message);

public abstract class ApiException : Exception;

public sealed class ResourceNotFoundException : ApiException;
public sealed class StateConflictException : ApiException;
public sealed class ForbiddenException : ApiException;
public sealed class UnauthenticatedException : ApiException;
public sealed class ServiceUnavailableException(string code) : ApiException
{
    public string Code { get; } = code;
}
