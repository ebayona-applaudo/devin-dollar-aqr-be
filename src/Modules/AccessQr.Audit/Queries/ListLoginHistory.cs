using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Audit.Queries;

public sealed record ListLoginHistory(ListPage Page);

public static class LoginHistoryPlatforms
{
    public const string BackOffice = "BACKOFFICE";
    public const string WebApp = "WEBAPP";

    public static string ToCode(string platform) => platform switch
    {
        LoginPlatforms.BackOffice => BackOffice,
        LoginPlatforms.WebApp => WebApp,
        _ => platform
    };
}

public sealed record LoginHistoryItem(
    Guid Id, Guid? UserId, string UserCode, string UserName, string Email, IReadOnlyList<string> Roles,
    string Platform, DateTimeOffset LoggedInAt, string IpAddress);

public sealed record LoginHistoryResult(Pagination Pagination, LoginHistoryItem[] Items);

public static class ListLoginHistoryHandler
{
    private static readonly Dictionary<string, Func<IQueryable<LoginRecord>, bool, IOrderedQueryable<LoginRecord>>> Sorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["loggedInAt"] = ListQuery.Sort((LoginRecord record) => record.OccurredAtUtc)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    [NonTransactional]
    public static async Task<LoginHistoryResult> Handle(ListLoginHistory request, AuditDbContext db,
        ILoginHistoryUserLookup users, ILoginHistoryRoleNames roleNames, CancellationToken cancellationToken)
    {
        var records = db.LoginRecords.AsNoTracking().Where(record => record.Result == LoginResults.Success);
        var (pagination, page) = await ListQuery.ReadAsync(records, request.Page, Sorts, "loggedInAt", true,
            record => record.Id, cancellationToken);
        if (page.Length == 0)
            return new LoginHistoryResult(pagination, []);

        var queries = page.Where(record => record.UserId is not null)
            .DistinctBy(record => (record.UserId, record.Platform))
            .Select(record => new LoginHistoryUserQuery(record.UserId!.Value, record.Platform, record.Email))
            .ToArray();
        var resolved = await users.ResolveAsync(queries, cancellationToken);
        var currentRoles = (await roleNames.GetCurrentNamesAsync(cancellationToken))
            .DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);

        return new LoginHistoryResult(pagination, page.Select(record =>
        {
            var user = record.UserId is { } userId && resolved.TryGetValue((userId, record.Platform), out var info)
                ? info
                : null;
            // The shared lookup shows the stored email in place of a missing code; the list leaves it empty.
            var code = user is null || user.Code == record.Email ? string.Empty : user.Code;
            var roles = record.GetRoles()
                .Select(role => currentRoles.GetValueOrDefault(role.Trim(), role))
                .ToArray();
            return new LoginHistoryItem(record.Id, record.UserId, code, user?.DisplayName ?? string.Empty,
                record.Email, roles, LoginHistoryPlatforms.ToCode(record.Platform), record.OccurredAtUtc,
                record.IpAddress);
        }).ToArray());
    }
}
