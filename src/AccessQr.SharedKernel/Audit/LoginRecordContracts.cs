namespace AccessQr.SharedKernel.Audit;

public interface IAppendOnlyRecord;

public static class LoginPlatforms
{
    public const string BackOffice = "BackOffice";
    public const string WebApp = "Web App";
}

public static class AuthenticationMethods
{
    public const string SsoAd = "SSO_AD";
    public const string ExternalCredentials = "EXTERNAL_CREDENTIALS";
}

public static class LoginResults
{
    public const string Success = "Exitoso";
    public const string NoPermissions = "Sin permisos";
}

public sealed record LoginRecordEntry(
    string? SessionId,
    string ClientId,
    Guid UserId,
    string Email,
    IReadOnlyList<string> Roles,
    string Platform,
    string AuthenticationMethod,
    string Company,
    DateTimeOffset OccurredAtUtc,
    string IpAddress,
    string Result);

public interface ILoginRecordWriter
{
    Task RecordAsync(LoginRecordEntry entry, CancellationToken cancellationToken = default);
}

public sealed record UserCodedAssignment(Guid UserId, string Code);

public interface IWebAppUserCodeProvider
{
    Task<IReadOnlyList<UserCodedAssignment>> GetCodesAsync(
        IReadOnlyCollection<Guid> userIds,
        CancellationToken cancellationToken = default);
}

public sealed record LoginHistoryUserInfo(string Code, string DisplayName, string Email);

public sealed record LoginHistoryUserQuery(Guid UserId, string Platform, string StoredEmail);

public interface ILoginHistoryUserLookup
{
    Task<IReadOnlyDictionary<(Guid UserId, string Platform), LoginHistoryUserInfo>> ResolveAsync(
        IReadOnlyCollection<LoginHistoryUserQuery> queries,
        CancellationToken cancellationToken = default);
}
