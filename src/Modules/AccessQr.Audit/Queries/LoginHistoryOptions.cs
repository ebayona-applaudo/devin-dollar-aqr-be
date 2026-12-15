using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Audit.Queries;

public sealed record LoginHistoryUserOptions(string? Query, Guid[] UserIds);
public sealed record LoginHistoryUserOption(Guid UserId, string Code, string Name, string Email);
public sealed record LoginHistoryRoleOptions;

public static class LoginHistoryUserOptionsHandler
{
    [NonTransactional]
    public static async Task<LoginHistoryUserOption[]> Handle(LoginHistoryUserOptions request,
        AuditDbContext db, ILoginHistoryUserLookup lookup, CancellationToken cancellationToken)
    {
        var records = ListLoginHistoryHandler.SuccessfulRecords(db);
        if (request.UserIds.Length > 0)
            records = records.Where(record => record.UserId.HasValue && EF.Parameter(request.UserIds).Contains(record.UserId.Value));
        var resolved = await ListLoginHistoryHandler.ResolveDistinctAsync(records, lookup, cancellationToken);
        var storedEmails = request.Query is { } query
            ? await records.Where(record => record.UserId.HasValue).WhereTextContains(record => record.Email, query)
                .Select(record => new { record.UserId, record.Platform })
                .Distinct().ToArrayAsync(cancellationToken)
            : [];
        var matchingEmails = storedEmails.Select(row => (row.UserId!.Value, row.Platform)).ToHashSet();
        return resolved
            .Where(pair => request.Query is null || ListLoginHistoryHandler.MatchesUser(pair.Value, request.Query)
                || matchingEmails.Contains(pair.Key))
            .Select(pair => new LoginHistoryUserOption(pair.Key.Item1, pair.Value.Code,
                pair.Value.DisplayName, pair.Value.Email))
            .OrderBy(option => string.IsNullOrEmpty(option.Name) ? option.Email : option.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(option => option.UserId)
            .ThenBy(option => option.Code, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(option => option.UserId)
            .Take(20).ToArray();
    }
}

public static class LoginHistoryRoleOptionsHandler
{
    [NonTransactional]
    public static async Task<string[]> Handle(LoginHistoryRoleOptions request, ILoginHistoryRoleNames names,
        CancellationToken cancellationToken) =>
        (await names.GetCurrentNamesAsync(cancellationToken))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
