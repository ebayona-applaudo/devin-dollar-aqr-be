using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record HikCentralProfileApprover(Guid UserId, string Name, string Email);

public sealed record HikCentralProfileListItem(
    Guid Id, string HikCentralId, string Name, string Description, string SchedulesText,
    HikCentralProfileApprover? MainApprover, HikCentralProfileApprover? BackupApprover,
    string Classification, bool RequiresApprover);

public sealed record HikCentralSyncSummary(DateTimeOffset? LastSyncedAt);

public sealed record HikCentralProfileListResult(
    string Section, HikCentralSyncSummary Sync, Pagination Pagination, HikCentralProfileListItem[] Items);

public sealed class ListHikCentralProfiles(CatalogsDbContext db)
{
    public const string WithoutMain = "WITHOUT_MAIN";
    public const string WithMain = "WITH_MAIN";
    public const string NoApproverRequired = "NO_APPROVER_REQUIRED";

    private static readonly Dictionary<string, Func<IQueryable<HikCentralProfile>, bool,
        IOrderedQueryable<HikCentralProfile>>> Sorts = new(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = ListQuery.TextSort((HikCentralProfile row) => row.Name)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    public async Task<HikCentralProfileListResult> HandleAsync(string section, ListPage page,
        CancellationToken cancellationToken, Guid? pinnedProfileId = null)
    {
        var active = db.HikCentralProfiles.AsNoTracking()
            .Where(profile => profile.SyncState == HikCentralProfileSyncState.Active);
        var requiresApprover = active.Where(profile => !db.HikCentralExemptProfileNames.Any(exempt =>
            EF.Functions.Collate(exempt.Name.Trim(), ListQuery.TextCollation) == profile.Name.Trim()));
        var rows = section switch
        {
            WithoutMain => requiresApprover.Where(profile => !db.ProfileApprovers.Any(approver =>
                approver.ProfileId == profile.Id && approver.Role == ApproverRole.Main)),
            WithMain => requiresApprover.Where(profile => db.ProfileApprovers.Any(approver =>
                approver.ProfileId == profile.Id && approver.Role == ApproverRole.Main)),
            NoApproverRequired => active.Where(profile => db.HikCentralExemptProfileNames.Any(exempt =>
                EF.Functions.Collate(exempt.Name.Trim(), ListQuery.TextCollation) == profile.Name.Trim())),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

        var sorts = Sorts;
        if (page.Page == 1 && pinnedProfileId is { } pin)
        {
            sorts = new(StringComparer.OrdinalIgnoreCase)
            {
                ["name"] = (query, descending) => descending
                    ? query.OrderByDescending(row => row.Id == pin)
                        .ThenByDescending(row => EF.Functions.Collate(row.Name, ListQuery.TextCollation))
                    : query.OrderByDescending(row => row.Id == pin)
                        .ThenBy(row => EF.Functions.Collate(row.Name, ListQuery.TextCollation))
            };
        }
        var (pagination, profiles) = await ListQuery.ReadAsync(rows, page, sorts, "name", false,
            row => row.Id, cancellationToken);
        var ids = profiles.Select(profile => profile.Id).ToArray();
        var approvers = await db.ProfileApprovers.AsNoTracking().Where(row => ids.Contains(row.ProfileId))
            .Join(db.ApproverAccounts.AsNoTracking(), row => row.UserId, account => account.Id,
                (row, account) => new { row.ProfileId, row.Role, Details = new HikCentralProfileApprover(row.UserId,
                    (account.GivenName + " " + account.Surname).Trim(), account.Email) })
            .ToDictionaryAsync(row => (row.ProfileId, row.Role), row => row.Details, cancellationToken);
        var exemptSection = section == NoApproverRequired;
        var classification = section switch
        {
            WithMain => "WITH_APPROVER",
            NoApproverRequired => NoApproverRequired,
            _ => "WITHOUT_APPROVER"
        };
        var items = profiles.Select(profile => new HikCentralProfileListItem(profile.Id, profile.HikCentralId,
            profile.Name, profile.Description, profile.SchedulesText,
            approvers.GetValueOrDefault((profile.Id, ApproverRole.Main)),
            approvers.GetValueOrDefault((profile.Id, ApproverRole.Backup)), classification, !exemptSection))
            .ToArray();
        var lastSyncedAt = await db.HikCentralProfileSyncRuns
            .Where(run => run.Result == HikCentralSyncResult.Success)
            .MaxAsync(run => (DateTimeOffset?)run.EndedAt, cancellationToken);

        return new HikCentralProfileListResult(section,
            new HikCentralSyncSummary(lastSyncedAt?.ToUniversalTime()), pagination, items);
    }
}
