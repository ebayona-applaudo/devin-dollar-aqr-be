using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.IdentityAccess.Queries;

public sealed record ListUsers(ListPage Page, string Tab, string? Search, string? Code, string? Name, string? Email,
    string? Department, string? Role, DateTimeOffset? CreatedFrom, DateTimeOffset? CreatedTo,
    DateTimeOffset? UpdatedFrom, DateTimeOffset? UpdatedTo);

public sealed record UserListCounters(int Active, int Inactive, int Archived);
public sealed record UserListRole(Guid Id, string Name);
public sealed record UserListItem(Guid Id, string? UserCode, string Email, string FirstName, string LastName,
    string? Department, string Status, DateTimeOffset? ArchivedAt, UserListRole[] Roles,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool HasHierarchicalProtection);
public sealed record UserListResult(string Tab, UserListCounters Counters, Pagination Pagination, UserListItem[] Users);

public static class ListUsersHandler
{
    internal sealed record UserRow
    {
        public Guid Id { get; init; }
        public string? Code { get; init; }
        public required string Email { get; init; }
        public required string FirstName { get; init; }
        public required string LastName { get; init; }
        public string? Department { get; init; }
        public UserStatus Status { get; init; }
        public DateTimeOffset? ArchivedAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public string? LowestRole { get; init; }
        public required UserListRole[] Roles { get; init; }
    }

    private static readonly Dictionary<string, Func<IQueryable<UserRow>, bool, IOrderedQueryable<UserRow>>> Sorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["userCode"] = (rows, desc) => desc
                ? rows.OrderByDescending(row => row.Code!.Length).ThenByDescending(row => row.Code)
                : rows.OrderBy(row => row.Code!.Length).ThenBy(row => row.Code),
            ["name"] = (rows, desc) => desc
                ? rows.OrderByDescending(row => EF.Functions.Collate(row.FirstName, ListQuery.TextCollation))
                    .ThenByDescending(row => EF.Functions.Collate(row.LastName, ListQuery.TextCollation))
                : rows.OrderBy(row => EF.Functions.Collate(row.FirstName, ListQuery.TextCollation))
                    .ThenBy(row => EF.Functions.Collate(row.LastName, ListQuery.TextCollation)),
            ["email"] = ListQuery.TextSort((UserRow row) => row.Email),
            ["department"] = ListQuery.TextSort((UserRow row) => row.Department!),
            ["roles"] = ListQuery.TextSort((UserRow row) => row.LowestRole!),
            ["status"] = ListQuery.Sort((UserRow row) => row.Status),
            ["createdAt"] = ListQuery.Sort((UserRow row) => row.CreatedAt),
            ["updatedAt"] = ListQuery.Sort((UserRow row) => row.UpdatedAt)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    private const string DefaultSort = "createdAt";

    [NonTransactional]
    public static async Task<UserListResult> Handle(ListUsers request, IdentityAccessDbContext db,
        CancellationToken cancellationToken)
    {
        var users = BackofficeUsers(db);
        var counters = await users.GroupBy(_ => 1)
            .Select(group => new UserListCounters(
                group.Count(user => user.ArchivedAt == null && user.Status == UserStatus.Active),
                group.Count(user => user.ArchivedAt == null && user.Status == UserStatus.Inactive),
                group.Count(user => user.ArchivedAt != null)))
            .SingleOrDefaultAsync(cancellationToken) ?? new UserListCounters(0, 0, 0);
        var (pagination, page) = await ListQuery.ReadAsync(Filter(request, db, users), request.Page, Sorts,
            DefaultSort, false, row => row.Id, cancellationToken);
        var items = page.Select(row => new UserListItem(row.Id, row.Code, row.Email, row.FirstName, row.LastName,
            row.Department, row.Status == UserStatus.Active && row.ArchivedAt == null ? "ACTIVE" : "INACTIVE",
            row.ArchivedAt, row.Roles, row.CreatedAt, row.UpdatedAt,
            row.Roles.Any(role => role.Name == ActiveSystemAdministrators.RoleName))).ToArray();
        return new UserListResult(request.Tab, counters, pagination, items);
    }

    internal static IOrderedQueryable<UserRow> ExportRows(ListUsers request, IdentityAccessDbContext db) =>
        ListQuery.Order(Filter(request, db, BackofficeUsers(db)), request.Page, Sorts, DefaultSort, false, row => row.Id);

    private static IQueryable<User> BackofficeUsers(IdentityAccessDbContext db) =>
        db.Users.AsNoTracking().Where(user => user.Roles.Any());

    private static IQueryable<UserRow> Filter(ListUsers request, IdentityAccessDbContext db, IQueryable<User> users)
    {
        users = request.Tab switch
        {
            "ARCHIVED" => users.Where(user => user.ArchivedAt != null),
            "INACTIVE" => users.Where(user => user.ArchivedAt == null && user.Status == UserStatus.Inactive),
            _ => users.Where(user => user.ArchivedAt == null && user.Status == UserStatus.Active)
        };

        if (!string.IsNullOrEmpty(request.Search))
        {
            var pattern = ListQuery.LiteralContainsPattern(request.Search);
            users = users.Where(user =>
                EF.Functions.Like(EF.Functions.Collate(user.GivenName, ListQuery.TextCollation), pattern, "~") ||
                EF.Functions.Like(EF.Functions.Collate(user.Surname, ListQuery.TextCollation), pattern, "~") ||
                EF.Functions.Like(EF.Functions.Collate(user.Email, ListQuery.TextCollation), pattern, "~") ||
                EF.Functions.Like(EF.Functions.Collate(user.Department!, ListQuery.TextCollation), pattern, "~"));
        }

        var roles = db.BackofficeRoles.AsNoTracking();
        if (!string.IsNullOrEmpty(request.Role))
        {
            var matchingRoles = roles.WhereTextContains(role => role.Name, request.Role);
            users = users.Where(user => user.Roles.Any(link => matchingRoles.Any(role => role.Id == link.RoleId)));
        }

        return users
            .WhereTextContains(user => user.BusinessCode!, request.Code)
            .WhereTextContains(user => user.GivenName + " " + user.Surname, request.Name)
            .WhereTextContains(user => user.Email, request.Email)
            .WhereTextContains(user => user.Department!, request.Department)
            .WhereRange(user => user.CreatedAt, request.CreatedFrom, request.CreatedTo)
            .WhereRange(user => user.UpdatedAt, request.UpdatedFrom, request.UpdatedTo)
            .Select(user => new UserRow
            {
                Id = user.Id,
                Code = user.BusinessCode,
                Email = user.Email,
                FirstName = user.GivenName,
                LastName = user.Surname,
                Department = user.Department,
                Status = user.Status,
                ArchivedAt = user.ArchivedAt,
                CreatedAt = user.CreatedAt,
                UpdatedAt = user.UpdatedAt,
                LowestRole = string.Equals(request.Page.SortBy, "roles", StringComparison.OrdinalIgnoreCase)
                    ? roles.Where(role => user.Roles.Any(link => link.RoleId == role.Id))
                        .OrderBy(role => EF.Functions.Collate(role.Name, ListQuery.TextCollation))
                        .Select(role => role.Name).FirstOrDefault()
                    : null,
                Roles = (from link in user.Roles
                         join role in roles on link.RoleId equals role.Id
                         orderby EF.Functions.Collate(role.Name, ListQuery.TextCollation), role.Id
                         select new UserListRole(role.Id, role.Name)).ToArray()
            });
    }
}
