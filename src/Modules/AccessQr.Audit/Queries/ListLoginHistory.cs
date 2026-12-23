using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Audit.Queries;

public sealed record ListLoginHistory(ListPage Page, string? User, Guid[] UserIds, string? Role,
    string[] Platforms, DateTimeOffset? From, DateTimeOffset? To, string? Ip);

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

    public static string FromCode(string code) => code switch
    {
        BackOffice => LoginPlatforms.BackOffice,
        WebApp => LoginPlatforms.WebApp,
        _ => throw new ArgumentOutOfRangeException(nameof(code))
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
            ["loggedInAt"] = ListQuery.Sort((LoginRecord record) => record.OccurredAtUtc),
            ["platform"] = ListQuery.TextSort((LoginRecord record) => record.Platform),
            ["ip"] = ListQuery.TextSort((LoginRecord record) => record.IpAddress ?? string.Empty)
        };

    public static IEnumerable<string> SortKeys => [.. Sorts.Keys, "user", "roles"];

    [NonTransactional]
    public static async Task<LoginHistoryResult> Handle(ListLoginHistory request, AuditDbContext db,
        ILoginHistoryUserLookup users, ILoginHistoryRoleNames roleNames, CancellationToken cancellationToken)
    {
        var (records, resolved) = await FilterAsync(request, db, users, cancellationToken);
        var (pagination, page) = request.Page.SortBy?.ToLowerInvariant() switch
        {
            "user" => await ReadUserSortedAsync(records, request.Page,
                resolved ??= await ResolveDistinctAsync(records, users, cancellationToken), cancellationToken),
            "roles" => await ReadRoleSortedAsync(db, records, request.Page, cancellationToken),
            _ => await ListQuery.ReadAsync(records, request.Page, Sorts, "loggedInAt", true,
                record => record.Id, cancellationToken)
        };
        if (page.Length == 0)
            return new LoginHistoryResult(pagination, []);

        resolved ??= await users.ResolveAsync(page.Where(record => record.UserId is not null)
            .DistinctBy(record => (record.UserId, record.Platform))
            .Select(record => new LoginHistoryUserQuery(record.UserId!.Value, record.Platform, record.Email))
            .ToArray(), cancellationToken);
        var currentRoles = await RoleNamesAsync(roleNames, cancellationToken);
        return new LoginHistoryResult(pagination, page.Select(record => Map(record, resolved, currentRoles)).ToArray());
    }

    public static async Task<(int Count, IAsyncEnumerable<LoginHistoryItem> Rows)> PrepareExportAsync(
        ListLoginHistory request, AuditDbContext db, ILoginHistoryUserLookup users, ILoginHistoryRoleNames roleNames,
        CancellationToken cancellationToken)
    {
        var (records, resolved) = await FilterAsync(request, db, users, cancellationToken);
        var count = await records.CountAsync(cancellationToken);
        return (count, count == 0 ? AsyncEnumerable.Empty<LoginHistoryItem>()
            : ReadExportRowsAsync(request.Page, db, records, resolved, users, roleNames));
    }

    private static async IAsyncEnumerable<LoginHistoryItem> ReadExportRowsAsync(ListPage sort, AuditDbContext db,
        IQueryable<LoginRecord> records, IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo>? resolved,
        ILoginHistoryUserLookup users, ILoginHistoryRoleNames roleNames,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        resolved ??= await ResolveDistinctAsync(records, users, cancellationToken);
        var currentRoles = await RoleNamesAsync(roleNames, cancellationToken);
        if (string.Equals(sort.SortBy, "user", StringComparison.OrdinalIgnoreCase))
        {
            var (_, ids) = await ReadUserIdsAsync(records, sort with { PageSize = int.MaxValue }, resolved, cancellationToken);
            foreach (var batch in ids.Chunk(1000))
            {
                var selected = await records.Where(record => EF.Parameter(batch).Contains(record.Id))
                    .ToDictionaryAsync(record => record.Id, cancellationToken);
                foreach (var id in batch)
                    if (selected.TryGetValue(id, out var record))
                        yield return Map(record, resolved, currentRoles, usePlatformCode: false);
            }
            yield break;
        }

        var ordered = string.Equals(sort.SortBy, "roles", StringComparison.OrdinalIgnoreCase)
            ? OrderByRole(db, records, sort.Descending)
            : ListQuery.Order(records, sort, Sorts, "loggedInAt", true, record => record.Id);
        await foreach (var record in ordered.AsAsyncEnumerable().WithCancellation(cancellationToken))
            yield return Map(record, resolved, currentRoles, usePlatformCode: false);
    }

    private static async Task<(IQueryable<LoginRecord>, IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo>?)>
        FilterAsync(ListLoginHistory request, AuditDbContext db, ILoginHistoryUserLookup users, CancellationToken cancellationToken)
    {
        var records = SuccessfulRecords(db, request.Role)
            .WhereFixedValues(record => record.Platform, request.Platforms)
            .WhereRange(record => record.OccurredAtUtc, request.From, request.To)
            .WhereTextContains(record => record.IpAddress ?? string.Empty, request.Ip);
        if (request.UserIds.Length > 0)
            records = records.Where(record => record.UserId.HasValue && EF.Parameter(request.UserIds).Contains(record.UserId.Value));

        IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo>? resolved = null;
        if (!string.IsNullOrEmpty(request.User))
        {
            resolved = await ResolveDistinctAsync(records, users, cancellationToken);
            var matching = resolved.Where(pair => MatchesUser(pair.Value, request.User)).Select(pair => pair.Key).ToArray();
            var backoffice = matching.Where(key => key.Item2 == LoginPlatforms.BackOffice).Select(key => key.Item1).ToArray();
            var webApp = matching.Where(key => key.Item2 == LoginPlatforms.WebApp).Select(key => key.Item1).ToArray();
            var pattern = ListQuery.LiteralContainsPattern(request.User);
            records = records.Where(record =>
                EF.Functions.Like(EF.Functions.Collate(record.Email, ListQuery.TextCollation), pattern, "~") ||
                (record.UserId.HasValue &&
                    ((record.Platform == LoginPlatforms.BackOffice && EF.Parameter(backoffice).Contains(record.UserId.Value)) ||
                     (record.Platform == LoginPlatforms.WebApp && EF.Parameter(webApp).Contains(record.UserId.Value)))));
        }

        return (records, resolved);
    }

    private static async Task<Dictionary<string, string>> RoleNamesAsync(
        ILoginHistoryRoleNames roleNames, CancellationToken cancellationToken) =>
        (await roleNames.GetCurrentNamesAsync(cancellationToken))
            .DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);

    private static LoginHistoryItem Map(LoginRecord record,
        IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo> resolved, IReadOnlyDictionary<string, string> currentRoles,
        bool usePlatformCode = true)
    {
        var user = GetUser(resolved, record);
        var roles = record.GetRoles()
            .Select(role => currentRoles.GetValueOrDefault(role.Trim(), role))
            .ToArray();
        return new LoginHistoryItem(record.Id, record.UserId, user?.Code ?? string.Empty, user?.DisplayName ?? string.Empty,
            record.Email, roles, usePlatformCode ? LoginHistoryPlatforms.ToCode(record.Platform) : record.Platform,
            record.OccurredAtUtc,
            record.IpAddress ?? string.Empty);
    }

    internal static IQueryable<LoginRecord> SuccessfulRecords(AuditDbContext db, string? role = null)
    {
        var records = db.LoginRecords;
        var matching = string.IsNullOrEmpty(role) ? records : records.FromSql($"""
            SELECT r.*
            FROM audit.LoginRecords AS r
            WHERE EXISTS (
                SELECT 1 FROM OPENJSON(r.RolesJson) AS snapshot
                WHERE snapshot.[value] COLLATE Latin1_General_100_CI_AI
                    LIKE {ListQuery.LiteralContainsPattern(role)} ESCAPE N'~'
            )
            """);
        return matching.AsNoTracking().Where(record => record.Result == LoginResults.Success);
    }

    internal static async Task<IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo>> ResolveDistinctAsync(
        IQueryable<LoginRecord> records, ILoginHistoryUserLookup lookup, CancellationToken cancellationToken)
    {
        var queries = await records.Where(record => record.UserId.HasValue)
            .GroupBy(record => new { record.UserId, record.Platform })
            .Select(group => new LoginHistoryUserQuery(group.Key.UserId!.Value, group.Key.Platform,
                group.Min(record => record.Email)!))
            .ToArrayAsync(cancellationToken);
        return await lookup.ResolveAsync(queries, cancellationToken);
    }

    internal static bool MatchesUser(LoginHistoryUserInfo user, string query) =>
        user.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        user.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        user.Email.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static LoginHistoryUserInfo? GetUser(
        IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo> resolved, LoginRecord record) =>
        record.UserId is { } userId ? resolved.GetValueOrDefault((userId, record.Platform)) : null;

    private static Pagination Paginate(ListPage page, int total) =>
        new(page.Page, page.PageSize, total, (int)Math.Ceiling(total / (double)page.PageSize));

    private static async Task<(Pagination, LoginRecord[])> ReadUserSortedAsync(
        IQueryable<LoginRecord> records, ListPage page,
        IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo> resolved, CancellationToken cancellationToken)
    {
        var (total, ids) = await ReadUserIdsAsync(records, page, resolved, cancellationToken);
        if (ids.Length == 0)
            return (Paginate(page, total), []);
        var selected = await records.Where(record => ids.Contains(record.Id))
            .ToDictionaryAsync(record => record.Id, cancellationToken);
        return (Paginate(page, total), ids.Where(selected.ContainsKey).Select(id => selected[id]).ToArray());
    }

    private static async Task<(int Total, Guid[] Ids)> ReadUserIdsAsync(
        IQueryable<LoginRecord> records, ListPage page,
        IReadOnlyDictionary<(Guid, string), LoginHistoryUserInfo> resolved, CancellationToken cancellationToken)
    {
        var candidates = await records.Select(record => new { record.Id, record.Email, record.UserId, record.Platform })
            .ToArrayAsync(cancellationToken);
        var offset = (long)(page.Page - 1) * page.PageSize;
        if (offset >= candidates.Length)
            return (candidates.Length, []);

        string DisplayedValue(Guid? id, string platform, string email) =>
            id is { } userId && resolved.GetValueOrDefault((userId, platform)) is { Code.Length: > 0 } user
                ? user.Code : email;

        var keyed = candidates.Select(row => (row.Id, Key: UserSortKey.Create(DisplayedValue(row.UserId, row.Platform, row.Email))));
        var ordered = page.Descending ? keyed.OrderByDescending(row => row.Key) : keyed.OrderBy(row => row.Key);
        var ids = ordered.ThenBy(row => row.Id).Skip((int)offset).Take(page.PageSize).Select(row => row.Id).ToArray();
        return (candidates.Length, ids);
    }

    private static async Task<(Pagination, LoginRecord[])> ReadRoleSortedAsync(AuditDbContext db,
        IQueryable<LoginRecord> records, ListPage page, CancellationToken cancellationToken)
    {
        var total = await records.CountAsync(cancellationToken);
        var offset = (long)(page.Page - 1) * page.PageSize;
        if (offset >= total)
            return (Paginate(page, total), []);

        var items = await OrderByRole(db, records, page.Descending)
            .Skip((int)offset).Take(page.PageSize).ToArrayAsync(cancellationToken);
        return (Paginate(page, total), items);
    }

    private static IQueryable<LoginRecord> OrderByRole(AuditDbContext db, IQueryable<LoginRecord> records, bool descending)
    {
        var keys = db.Database.SqlQuery<RoleSortKey>($"""
            SELECT r.Id, COALESCE((
                SELECT MIN(snapshot.[value] COLLATE Latin1_General_100_CI_AS)
                FROM OPENJSON(r.RolesJson) AS snapshot
            ), N'') AS LowestRole
            FROM audit.LoginRecords AS r
            """);
        var rows = from record in records
                   join key in keys on record.Id equals key.Id
                   select new { Record = record, key.LowestRole };
        var ordered = descending ? rows.OrderByDescending(row => row.LowestRole) : rows.OrderBy(row => row.LowestRole);
        return ordered.ThenBy(row => row.Record.Id).Select(row => row.Record);
    }

    private sealed record RoleSortKey(Guid Id, string LowestRole);

    private readonly record struct UserSortKey(string Prefix, BigInteger? Number, string Raw) : IComparable<UserSortKey>
    {
        public static UserSortKey Create(string value)
        {
            var index = value.Length;
            while (index > 0 && char.IsAsciiDigit(value[index - 1]))
                index--;
            return index < value.Length && BigInteger.TryParse(value.AsSpan(index), NumberStyles.None,
                CultureInfo.InvariantCulture, out var number)
                ? new UserSortKey(value[..index], number, value)
                : new UserSortKey(value, null, value);
        }

        public int CompareTo(UserSortKey other)
        {
            var prefix = StringComparer.OrdinalIgnoreCase.Compare(Prefix, other.Prefix);
            if (prefix != 0) return prefix;
            var number = Nullable.Compare(Number, other.Number);
            return number == 0 ? StringComparer.OrdinalIgnoreCase.Compare(Raw, other.Raw) : number;
        }
    }
}
