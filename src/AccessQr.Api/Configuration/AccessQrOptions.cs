namespace AccessQr.Api.Configuration;

public sealed class IdentityOptions
{
    public const string Section = "Identity";

    public TimeSpan MaximumSession { get; init; }
    public TimeSpan IdleTimeout { get; init; }
    public TimeSpan AccessTokenLifetime { get; init; }
    public TimeSpan RefreshTokenLifetime { get; init; }
    public TimeSpan LoginHistoryRetention { get; init; }
    public TimeOnly LoginHistoryPurgeUtc { get; init; } = new(3, 0);
    public Dictionary<string, string> ClientPlatforms { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan ActivationLinkLifetime { get; init; }
    public TimeSpan ResetLinkLifetime { get; init; }
}

public sealed class HikCentralOptions
{
    public const string Section = "HikCentral";

    private TimeSpan[]? _retryDelays;

    public Uri? BaseUrl { get; init; }
    public string AppKey { get; init; } = string.Empty;
    public string AppSecret { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public bool TrustDevelopmentCertificate { get; init; }
    public TimeOnly ProfileSyncUtc { get; init; }
    public TimeOnly ChangeMonitoringUtc { get; init; }
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HealthCheckTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HealthCheckCacheDuration { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan[] RetryDelays { get => _retryDelays ?? []; init => _retryDelays = value; }

    internal void SetDefaultRetryDelays() =>
        _retryDelays ??= [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];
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
