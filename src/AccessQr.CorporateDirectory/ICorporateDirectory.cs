namespace AccessQr.CorporateDirectory;

/// <summary>Dollarcity's corporate directory (Microsoft Entra ID). Applies no domain rules.</summary>
public interface ICorporateDirectory
{
    /// <summary>Case-insensitive match on display name (partial), and on mail and user principal name from the start, as Graph <c>$search</c> does.</summary>
    /// <param name="query">Directory search text.</param>
    /// <param name="eligibility">Optional caller filter applied before the result limit.</param>
    /// <param name="cancellationToken">Cancels the directory search.</param>
    Task<DirectorySearchResult> SearchAsync(string query, Func<DirectoryUser, bool>? eligibility = null,
        CancellationToken cancellationToken = default);

    /// <summary>Exact, case-insensitive match on mail or user principal name.</summary>
    Task<DirectoryLookupResult> FindByEmailAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>Looks up many emails at once; emails missing from the result are not in the directory.</summary>
    Task<DirectoryBatchLookupResult> FindByEmailsAsync(IReadOnlyCollection<string> emails,
        CancellationToken cancellationToken = default);
}

public sealed record DirectoryUser(
    string Id,
    string DisplayName,
    string? GivenName,
    string? Surname,
    string? Mail,
    string UserPrincipalName,
    string? Department,
    bool AccountEnabled)
{
    public bool HasEmail(string email) =>
        string.Equals(Mail, email, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(UserPrincipalName, email, StringComparison.OrdinalIgnoreCase);
}

public enum DirectoryUnavailableReason
{
    /// <summary>The directory cannot be reached or answered an HTTP 5xx.</summary>
    Unreachable,

    /// <summary>The directory did not answer within the call timeout.</summary>
    Timeout
}

public abstract record DirectorySearchResult
{
    public sealed record Found(IReadOnlyList<DirectoryUser> Users) : DirectorySearchResult;
    public sealed record QueryTooShort : DirectorySearchResult;
    public sealed record Unavailable(DirectoryUnavailableReason Reason) : DirectorySearchResult;
}

public abstract record DirectoryLookupResult
{
    public sealed record Found(DirectoryUser User) : DirectoryLookupResult;
    public sealed record NotFound : DirectoryLookupResult;
    public sealed record Unavailable(DirectoryUnavailableReason Reason) : DirectoryLookupResult;
}

public abstract record DirectoryBatchLookupResult
{
    /// <summary>Users keyed by the requested email (case-insensitive).</summary>
    public sealed record Found(IReadOnlyDictionary<string, DirectoryUser> UsersByEmail) : DirectoryBatchLookupResult;
    public sealed record Unavailable(DirectoryUnavailableReason Reason) : DirectoryBatchLookupResult;
}

public static class DirectorySearch
{
    public const int MinimumQueryLength = 2;
    public const int MaximumResults = 20;

    public static bool TryNormalize(string? query, out string normalized)
    {
        normalized = query?.Trim() ?? string.Empty;
        return normalized.Length >= MinimumQueryLength;
    }

    public static IReadOnlyList<DirectoryUser> Order(IEnumerable<DirectoryUser> users) =>
        users.OrderBy(user => user.DisplayName, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(user => user.UserPrincipalName, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumResults)
            .ToList();
}
