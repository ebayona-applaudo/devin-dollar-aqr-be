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
    private sealed record UserRow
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

    [NonTransactional]
    public static async Task<UserListResult> Handle(ListUsers request, IdentityAccessDbContext db,
        CancellationToken cancellationToken)
    {
        var users = db.Users.AsNoTracking().Where(user => user.Roles.Any());
        var counters = await users.GroupBy(_ => 1)
            .Select(group => new UserListCounters(
                group.Count(user => user.ArchivedAt == null && user.Status == UserStatus.Active),
                group.Count(user => user.ArchivedAt == null && user.Status == UserStatus.Inactive),
                group.Count(user => user.ArchivedAt != null)))
            .SingleOrDefaultAsync(cancellationToken) ?? new UserListCounters(0, 0, 0);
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

        var rows = users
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
                    : null
            });
        var (pagination, page) = await ListQuery.ReadAsync(rows, request.Page, Sorts, "createdAt", false,
            row => row.Id, cancellationToken);
        if (page.Length == 0)
            return new UserListResult(request.Tab, counters, pagination, []);

        var ids = page.Select(row => row.Id).ToArray();
        var links = await (from link in db.Set<UserRole>().AsNoTracking()
                           join role in roles on link.RoleId equals role.Id
                           where ids.Contains(link.UserId)
                           orderby EF.Functions.Collate(role.Name, ListQuery.TextCollation), role.Id
                           select new { link.UserId, Role = new UserListRole(role.Id, role.Name) })
            .ToListAsync(cancellationToken);
        var rolesByUser = links.ToLookup(link => link.UserId, link => link.Role);

        var items = page.Select(row => new UserListItem(row.Id, row.Code, row.Email, row.FirstName, row.LastName,
            row.Department, row.Status == UserStatus.Active && row.ArchivedAt == null ? "ACTIVE" : "INACTIVE",
            row.ArchivedAt, rolesByUser[row.Id].ToArray(), row.CreatedAt, row.UpdatedAt,
            rolesByUser[row.Id].Any(role => role.Name == ActiveSystemAdministrators.RoleName))).ToArray();
        return new UserListResult(request.Tab, counters, pagination, items);
    }
}
