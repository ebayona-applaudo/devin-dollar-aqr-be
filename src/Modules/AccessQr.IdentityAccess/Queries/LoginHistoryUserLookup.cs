using System.Globalization;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Queries;

public static class LoginUserCodeSelector
{
    private static readonly string[] WebAppPrefixes = ["ADM-", "DC-", "ANF-"];

    public static string SelectCode(
        string platform,
        string? backofficeCode,
        IEnumerable<string>? webAppCodes,
        string storedEmail)
    {
        if (string.Equals(platform, LoginPlatforms.WebApp, StringComparison.Ordinal))
        {
            var selected = SelectWebAppCode(webAppCodes);
            return selected ?? storedEmail;
        }

        return string.IsNullOrWhiteSpace(backofficeCode) ? storedEmail : backofficeCode.Trim();
    }

    private static string? SelectWebAppCode(IEnumerable<string>? codes)
    {
        if (codes is null)
            return null;

        var normalized = codes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .ToList();

        if (normalized.Count == 0)
            return null;

        foreach (var prefix in WebAppPrefixes)
        {
            var matching = normalized
                .Where(code => code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matching.Count > 0)
                return matching.OrderBy(code => ParseSortKey(code, prefix)).First();
        }

        return null;
    }

    private static (bool HasNumber, long Number, string Raw) ParseSortKey(string code, string prefix)
    {
        var suffix = code[prefix.Length..];
        return long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? (false, number, code)
            : (true, long.MaxValue, code);
    }
}

public sealed class LoginHistoryUserLookup(
    IdentityAccessDbContext db,
    IEnumerable<IWebAppUserCodeProvider> webAppCodeProviders) : ILoginHistoryUserLookup
{
    public async Task<IReadOnlyDictionary<(Guid UserId, string Platform), LoginHistoryUserInfo>> ResolveAsync(
        IReadOnlyCollection<LoginHistoryUserQuery> queries,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<(Guid UserId, string Platform), LoginHistoryUserInfo>();
        if (queries.Count == 0)
            return result;

        var userIds = queries.Select(q => q.UserId).Distinct().ToArray();
        var users = await db.Users.AsNoTracking()
            .Where(u => EF.Parameter(userIds).Contains(u.Id))
            .Select(u => new { u.Id, u.BusinessCode, u.GivenName, u.Surname, u.Email })
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        var webAppCodesByUser = new Dictionary<Guid, List<string>>();
        var webAppUserIds = queries
            .Where(q => string.Equals(q.Platform, LoginPlatforms.WebApp, StringComparison.Ordinal) && users.ContainsKey(q.UserId))
            .Select(q => q.UserId)
            .Distinct()
            .ToArray();

        if (webAppUserIds.Length > 0)
        {
            foreach (var provider in webAppCodeProviders)
            {
                var assignments = await provider.GetCodesAsync(webAppUserIds, cancellationToken);
                foreach (var assignment in assignments)
                {
                    if (!webAppCodesByUser.TryGetValue(assignment.UserId, out var list))
                    {
                        list = [];
                        webAppCodesByUser[assignment.UserId] = list;
                    }
                    list.Add(assignment.Code);
                }
            }
        }

        foreach (var query in queries)
        {
            var key = (query.UserId, query.Platform);
            if (result.ContainsKey(key))
                continue;

            if (!users.TryGetValue(query.UserId, out var user))
            {
                result[key] = new LoginHistoryUserInfo(string.Empty, string.Empty, query.StoredEmail);
                continue;
            }

            var displayName = $"{user.GivenName} {user.Surname}".Trim();
            webAppCodesByUser.TryGetValue(query.UserId, out var webAppCodes);
            var code = LoginUserCodeSelector.SelectCode(query.Platform, user.BusinessCode, webAppCodes, query.StoredEmail);
            result[key] = new LoginHistoryUserInfo(code == query.StoredEmail ? string.Empty : code, displayName, user.Email);
        }

        return result;
    }
}
