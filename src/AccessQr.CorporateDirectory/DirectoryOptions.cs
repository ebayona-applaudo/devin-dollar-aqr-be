namespace AccessQr.CorporateDirectory;

public enum DirectoryProvider
{
    Graph,
    Fake
}

public sealed class DirectoryOptions
{
    public const string Section = "Directory";

    public DirectoryProvider Provider { get; init; } = DirectoryProvider.Graph;
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int SearchRateLimitPerMinute { get; init; } = 60;
    public TimeSpan DeactivationInterval { get; init; }
    public string[] EmployeeDomains { get; init; } = [];
    public string[] ApproverDomains { get; init; } = [];
    public string SeedPath { get; init; } = "seed/directory-users.json";

    public bool IsEmployeeEmail(string email) => HasDomain(email, EmployeeDomains);

    public bool IsApproverEmail(string email) => HasDomain(email, ApproverDomains);

    private static bool HasDomain(string email, IEnumerable<string> domains) =>
        domains.Any(domain => email.EndsWith(domain, StringComparison.OrdinalIgnoreCase));
}

public sealed class MicrosoftGraphOptions
{
    public const string Section = "MicrosoftGraph";

    public string TenantId { get; init; } = string.Empty;
    public string ClientId { get; init; } = string.Empty;
    public string ClientSecret { get; init; } = string.Empty;
}
