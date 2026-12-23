using System.Net.Mail;
using System.Text.Json;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Api.Configuration;

public sealed record SaveProfileApprovers(string? MainEmail, string? BackupEmail, string? CorrelationId,
    Guid? MainId = null, Guid? BackupId = null);
public sealed record SavedProfileApprovers(Guid ProfileId, string ProfileName, HikCentralProfileApprover Main,
    HikCentralProfileApprover? Backup, DateTimeOffset ApproversUpdatedAt, string CorrelationId, bool EmailNotification);
public sealed record ApproverCandidate(string DirectoryId, string Name, string Email, bool Enabled);
public sealed record ApproverCandidates(ApproverCandidate[] Results, int Total);

public sealed class ProfileApproverValidationException(string code, params string[] fields) : Exception
{
    public string Code { get; } = code;
    public string[] Fields { get; } = fields;
}

public sealed class ProfileApproverAssignments(CatalogsDbContext db, ICorporateDirectory directory,
    IOptions<DirectoryOptions> options, IUtcClock clock, IAuditWriter audit, IDbContextOutbox outbox)
{
    public const string DirectoryUnavailable = "DIRECTORY_UNAVAILABLE";

    public async Task<ApproverCandidates> SearchAsync(string? search, CancellationToken ct)
    {
        if (!DirectorySearch.TryNormalize(search, out var query))
            throw new ProfileApproverValidationException("QUERY_TOO_SHORT", "search");

        var found = await directory.SearchAsync(query, ct);
        if (found is DirectorySearchResult.Unavailable)
            throw new ServiceUnavailableException(DirectoryUnavailable);
        if (found is not DirectorySearchResult.Found result)
            throw new ProfileApproverValidationException("QUERY_TOO_SHORT", "search");

        var users = DirectorySearch.Order(result.Users).Select(user => new ApproverCandidate(user.Id,
            user.DisplayName, CandidateEmail(query, user), user.AccountEnabled)).ToArray();
        return new(users, users.Length);
    }

    public async Task<SavedProfileApprovers> SaveAsync(Guid profileId, SaveProfileApprovers request,
        Guid? actorId, string actorEmail, string? originIp, CancellationToken ct)
    {
        var active = db.HikCentralProfiles.AsNoTracking()
            .Where(row => row.Id == profileId && row.SyncState == HikCentralProfileSyncState.Active);
        if (!await active.AnyAsync(ct))
            throw new ResourceNotFoundException("PROFILE_NOT_FOUND");

        var mainEmail = Normalize(request.MainEmail);
        var backupEmail = Normalize(request.BackupEmail);
        if (mainEmail is null)
            throw new ProfileApproverValidationException("MAIN_APPROVER_REQUIRED", "mainEmail");

        var invalidDomains = new List<string>();
        if (!Allowed(mainEmail))
            invalidDomains.Add("mainEmail");
        if (backupEmail is not null && !Allowed(backupEmail))
            invalidDomains.Add("backupEmail");
        if (invalidDomains.Count != 0)
            throw new ProfileApproverValidationException("DOMAIN_NOT_ALLOWED", invalidDomains.ToArray());
        if (mainEmail == backupEmail)
            throw Identical();

        var mainDirectoryUser = await LookupAsync(mainEmail, "mainEmail", ct);
        var backupDirectoryUser = backupEmail is null ? null : await LookupAsync(backupEmail, "backupEmail", ct);
        if (mainDirectoryUser.Id == backupDirectoryUser?.Id)
            throw Identical();
        if (request.CorrelationId?.Trim().Length > 128)
            throw new ProfileApproverValidationException("INVALID_FIELD", "correlationId");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var profile = await db.HikCentralProfiles.FromSql(
                $"SELECT * FROM [catalogs].[HikCentralProfiles] WITH (UPDLOCK) WHERE [Id] = {profileId}")
            .SingleOrDefaultAsync(ct);
        if (profile is null || profile.SyncState != HikCentralProfileSyncState.Active)
            throw new ResourceNotFoundException("PROFILE_NOT_FOUND");

        var identityOptions = new DbContextOptionsBuilder<IdentityAccessDbContext>()
            .UseSqlServer(db.Database.GetDbConnection()).Options;
        await using var identity = new IdentityAccessDbContext(identityOptions);
        await identity.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
        var now = clock.UtcNow;
        var accounts = new Dictionary<string, User>(StringComparer.Ordinal);
        var candidates = new List<(string Email, DirectoryUser DirectoryUser)> { (mainEmail, mainDirectoryUser) };
        if (backupEmail is not null && backupDirectoryUser is not null)
            candidates.Add((backupEmail, backupDirectoryUser));
        var addresses = candidates.Select(candidate =>
            (candidate.Email, User: candidate.DirectoryUser, Keys: AccountAddresses(candidate.DirectoryUser, candidate.Email)))
            .ToArray();
        var existingAccounts = new Dictionary<string, User>(StringComparer.Ordinal);
        foreach (var address in addresses.SelectMany(candidate => candidate.Keys)
                     .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var account = await identity.Users.FromSql(
                $"SELECT * FROM [identity_access].[Users] WITH (UPDLOCK, HOLDLOCK) WHERE [Email] = {address}")
                .SingleOrDefaultAsync(ct);
            if (account is not null)
                existingAccounts.Add(address, account);
        }
        foreach (var (email, user, keys) in addresses)
        {
            var account = keys.Select(address => existingAccounts.GetValueOrDefault(address))
                .FirstOrDefault(existing => existing is not null);
            if (account is null)
            {
                account = new User(keys[0], user.GivenName ?? user.DisplayName, user.Surname ?? "", user.Department,
                    UserOrigin.Dollarcity, UserStatus.Active, createdAt: now);
                identity.Users.Add(account);
                existingAccounts.Add(keys[0], account);
            }
            accounts.Add(email, account);
        }
        if (backupEmail is not null && accounts[mainEmail].Id == accounts[backupEmail].Id)
            throw Identical();
        await identity.SaveChangesAsync(ct);

        var stored = await db.ProfileApprovers.Where(row => row.ProfileId == profileId).ToDictionaryAsync(row => row.Role, ct);
        var userIds = stored.Values.Select(row => row.UserId).ToArray();
        var previous = await identity.Users.AsNoTracking().Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, ct);
        var beforeMain = Before(ApproverRole.Main);
        var beforeBackup = Before(ApproverRole.Backup);
        var main = Describe(accounts[mainEmail]);
        var backup = backupEmail is null ? null : Describe(accounts[backupEmail]);
        var correlationId = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? Guid.CreateVersion7().ToString() : request.CorrelationId.Trim();

        if (beforeMain?.UserId == main.UserId && beforeBackup?.UserId == backup?.UserId)
            return new(profileId, profile.Name, main, backup, profile.ApproversUpdatedAt ?? now, correlationId, false);

        outbox.Enroll(db);
        profile.ApproversUpdatedAt = now;
        await UpdateAsync(ApproverRole.Main, beforeMain, main);
        await UpdateAsync(ApproverRole.Backup, beforeBackup, backup);
        audit.Append(db, new AuditChange(actorId?.ToString() ?? actorEmail, "APPROVER_ASSIGNMENT",
            "PROFILE_APPROVERS", profileId.ToString(),
            JsonSerializer.Serialize(new { main = beforeMain, backup = beforeBackup }, JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new { actorId, actorEmail, main, backup }, JsonSerializerOptions.Web),
            originIp, correlationId));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await outbox.FlushOutgoingMessagesAsync();
        return new(profileId, profile.Name, main, backup, now, correlationId, false);

        HikCentralProfileApprover? Before(ApproverRole role) =>
            stored.TryGetValue(role, out var row) ? Describe(previous[row.UserId]) : null;

        async Task UpdateAsync(ApproverRole role, HikCentralProfileApprover? before, HikCentralProfileApprover? after)
        {
            if (before?.UserId == after?.UserId)
                return;
            if (before is not null)
                await outbox.PublishAsync(new ApproverRevoked(profileId, before.UserId, before.Email, role, correlationId));
            if (after is not null)
                await outbox.PublishAsync(new ApproverAssigned(profileId, after.UserId, after.Email, role, correlationId));
            stored.TryGetValue(role, out var row);
            if (after is null)
                db.ProfileApprovers.Remove(row!);
            else if (row is null)
                db.ProfileApprovers.Add(new ProfileApprover
                {
                    ProfileId = profileId, Role = role, UserId = after.UserId, AssignedAt = now
                });
            else
            {
                row.UserId = after.UserId;
                row.AssignedAt = now;
            }
        }
    }

    private static string? Normalize(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

    private string CandidateEmail(string query, DirectoryUser user)
    {
        var upn = user.UserPrincipalName;
        return string.Equals(query, upn, StringComparison.OrdinalIgnoreCase)
            || (user.Mail is { } mail && !Allowed(mail) && Allowed(upn))
            ? upn : user.Mail ?? upn;
    }

    private string[] AccountAddresses(DirectoryUser user, string submittedEmail) =>
        new[] { Normalize(user.Mail), Normalize(user.UserPrincipalName), submittedEmail }
            .OfType<string>().Where(Allowed).Distinct(StringComparer.Ordinal).ToArray();

    private bool Allowed(string email) =>
        MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && options.Value.IsApproverEmail(email);

    private async Task<DirectoryUser> LookupAsync(string email, string field, CancellationToken ct) =>
        await directory.FindByEmailAsync(email, ct) switch
        {
            DirectoryLookupResult.Found { User.AccountEnabled: true } found => found.User,
            DirectoryLookupResult.Found => throw new ProfileApproverValidationException("USER_INACTIVE_IN_AD", field),
            DirectoryLookupResult.Unavailable => throw new ServiceUnavailableException(DirectoryUnavailable),
            _ => throw new ProfileApproverValidationException("USER_NOT_FOUND_IN_AD", field)
        };

    private static ProfileApproverValidationException Identical() =>
        new("MAIN_AND_BACKUP_ARE_IDENTICAL", "backupEmail");

    private static HikCentralProfileApprover Describe(User user) =>
        new(user.Id, (user.GivenName + " " + user.Surname).Trim(), user.Email);
}
