using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace AccessQr.CorporateDirectory.Fake;

/// <summary>
/// Seeded stand-in for Microsoft Graph used during the build and in tests. The switches are in-process only and
/// never change the seed file.
/// </summary>
public sealed class FakeCorporateDirectory(IReadOnlyList<DirectoryUser> seed) : ICorporateDirectory
{
    private readonly ConcurrentDictionary<string, bool> _enabledOverrides = new(StringComparer.Ordinal);
    private volatile StrongBox<DirectoryUnavailableReason>? _unavailable;

    public IReadOnlyList<DirectoryUser> Users => seed.Select(WithCurrentStatus).ToList();

    public void MakeUnavailable(DirectoryUnavailableReason reason) => _unavailable = new(reason);

    public void MakeAvailable() => _unavailable = null;

    public void SetAccountEnabled(string email, bool enabled)
    {
        var user = seed.SingleOrDefault(candidate => candidate.HasEmail(email))
            ?? throw new ArgumentException($"'{email}' is not in the fake directory.", nameof(email));
        _enabledOverrides[user.Id] = enabled;
    }

    public Task<DirectorySearchResult> SearchAsync(string query, Func<DirectoryUser, bool>? eligibility = null,
        CancellationToken cancellationToken = default)
    {
        if (!DirectorySearch.TryNormalize(query, out var text))
            return Task.FromResult<DirectorySearchResult>(new DirectorySearchResult.QueryTooShort());
        if (_unavailable is { } unavailable)
            return Task.FromResult<DirectorySearchResult>(new DirectorySearchResult.Unavailable(unavailable.Value));

        var matches = Users.Where(user =>
            user.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            (user.Mail?.StartsWith(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
            user.UserPrincipalName.StartsWith(text, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<DirectorySearchResult>(new DirectorySearchResult.Found(
            DirectorySearch.Order(eligibility is null ? matches : matches.Where(eligibility))));
    }

    public Task<DirectoryLookupResult> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        if (_unavailable is { } unavailable)
            return Task.FromResult<DirectoryLookupResult>(new DirectoryLookupResult.Unavailable(unavailable.Value));

        var user = Find(email.Trim());
        return Task.FromResult<DirectoryLookupResult>(user is null
            ? new DirectoryLookupResult.NotFound()
            : new DirectoryLookupResult.Found(user));
    }

    public Task<DirectoryBatchLookupResult> FindByEmailsAsync(IReadOnlyCollection<string> emails,
        CancellationToken cancellationToken = default)
    {
        if (_unavailable is { } unavailable)
            return Task.FromResult<DirectoryBatchLookupResult>(new DirectoryBatchLookupResult.Unavailable(unavailable.Value));

        var found = new Dictionary<string, DirectoryUser>(StringComparer.OrdinalIgnoreCase);
        foreach (var email in emails.Select(email => email.Trim()))
        {
            if (Find(email) is { } user)
                found[email] = user;
        }

        return Task.FromResult<DirectoryBatchLookupResult>(new DirectoryBatchLookupResult.Found(found));
    }

    private DirectoryUser? Find(string email) =>
        seed.Where(user => user.HasEmail(email)).Select(WithCurrentStatus).SingleOrDefault();

    private DirectoryUser WithCurrentStatus(DirectoryUser user) =>
        _enabledOverrides.TryGetValue(user.Id, out var enabled) ? user with { AccountEnabled = enabled } : user;
}
