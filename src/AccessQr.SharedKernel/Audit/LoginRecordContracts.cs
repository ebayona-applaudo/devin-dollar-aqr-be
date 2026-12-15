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
    public const string FailedEmptyField = "Fallido - Campo vacío";
    public const string InvalidCredentials = "Credenciales inválidas";
    public const string AccountDisabled = "Cuenta deshabilitada";
    public const string LockoutActivated = "BLOQUEO_ACTIVADO";
    public const string Unlocked = "DESBLOQUEO";
}

public static class LoginUnlockCauses
{
    public const string Expiry = "EXPIRY";
    public const string PasswordReset = "PASSWORD_RESET";
}

public static class LoginUserAgents
{
    public const string MissingHeader = "unknown";
    public const string KeycloakEvent = "Desconocido";
    public const int MaxLength = 512;

    public static string Normalize(string? value, string fallback = MissingHeader)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var trimmed = value.Trim();
        return trimmed.Length <= MaxLength ? trimmed : trimmed[..MaxLength];
    }
}

public sealed record LoginRecordEntry(
    string? SessionId,
    string ClientId,
    Guid? UserId,
    string Email,
    IReadOnlyList<string> Roles,
    string Platform,
    string AuthenticationMethod,
    string Company,
    DateTimeOffset OccurredAtUtc,
    string? IpAddress,
    string Result,
    string UserAgent = LoginUserAgents.MissingHeader,
    string? KeycloakEventId = null,
    int? FailedAttempts = null,
    string? UnlockCause = null);

public sealed record LoginEventUserMatch(Guid UserId, string Company, string Email);

public interface ILoginEventUserLookup
{
    Task<LoginEventUserMatch?> FindAsync(
        string? keycloakUserId,
        string? email,
        CancellationToken cancellationToken = default);
}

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

/// <summary>Current Backoffice and Web App role names, used to show stored role snapshots in today's casing.</summary>
public interface ILoginHistoryRoleNames
{
    Task<IReadOnlyList<string>> GetCurrentNamesAsync(CancellationToken cancellationToken = default);
}
