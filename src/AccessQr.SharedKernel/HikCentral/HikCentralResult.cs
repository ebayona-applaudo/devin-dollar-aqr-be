namespace AccessQr.SharedKernel.HikCentral;

public abstract record HikCentralResult<T>
{
    private HikCentralResult() { }

    public sealed record Success(T Data) : HikCentralResult<T>;
    public sealed record Failure(HikCentralFailureKind Kind, string Code, string Message, string? HikCentralCode = null)
        : HikCentralResult<T>
    {
        public bool IsAuthenticationFailure { get; init; }
    }
}

public enum HikCentralFailureKind
{
    Connection,
    Business,
    Configuration,
    Unexpected
}

public static class HikCentralFailureCodes
{
    public const string InvalidResponse = "HIKCENTRAL_INVALID_RESPONSE";
}
