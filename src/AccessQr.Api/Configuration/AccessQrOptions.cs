namespace AccessQr.Api.Configuration;

public sealed class IdentityOptions
{
    public const string Section = "Identity";

    public TimeSpan MaximumSession { get; init; }
    public TimeSpan IdleTimeout { get; init; }
    public TimeSpan AccessTokenLifetime { get; init; }
    public TimeSpan RefreshTokenLifetime { get; init; }
    public TimeSpan LoginHistoryRetention { get; init; }
    public TimeSpan ActivationLinkLifetime { get; init; }
    public TimeSpan PasswordResetLinkLifetime { get; init; }
}

public sealed class DirectoryOptions
{
    public const string Section = "Directory";

    public TimeSpan DeactivationInterval { get; init; }
}

public sealed class HikCentralOptions
{
    public const string Section = "HikCentral";

    public Uri? BaseUrl { get; init; }
    public string AppKey { get; init; } = string.Empty;
    public string AppSecret { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public bool TrustDevelopmentCertificate { get; init; }
    public TimeOnly ProfileSyncUtc { get; init; }
    public TimeOnly ChangeMonitoringUtc { get; init; }
    public TimeSpan CallTimeout { get; init; }
    public TimeSpan[] RetryDelays { get; init; } = [];
}

public sealed class CredentialOptions
{
    public const string Section = "Credentials";

    public TimeSpan QrRetryInterval { get; init; }
    public TimeSpan QrGenerationLeadTime { get; init; }
    public int QrSendLimit { get; init; }
    public TimeSpan QrSendWindow { get; init; }
}

public sealed class PeopleOptions
{
    public const string Section = "People";

    public int AdministratorsPerBuilding { get; init; }
    public int AdministratorsPerTenant { get; init; }
}

public sealed class EmailOptions
{
    public const string Section = "Email";

    public TimeSpan[] RetryDelays { get; init; } = [];
    public string Language { get; init; } = string.Empty;
}
