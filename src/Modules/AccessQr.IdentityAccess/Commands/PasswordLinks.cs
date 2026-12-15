using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Commands;

public sealed class PasswordLinkOptions
{
    public TimeSpan ActivationValidity { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan ResetValidity { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromMinutes(30);
    public int MaxFailedAttempts { get; set; } = 7;
    public int MaxResetRequestsPerIp { get; set; } = 5;
    public TimeSpan ResetIpWindow { get; set; } = TimeSpan.FromMinutes(15);
    public int MaxResetLinksPerEmail { get; set; } = 3;
    public TimeSpan ResetEmailWindow { get; set; } = TimeSpan.FromHours(1);
    public string WebAppBaseUrl { get; set; } = "";
}

public sealed class IssuedPasswordLink(string url, DateTimeOffset expiresAt)
{
    public string Url { get; } = url;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

public sealed record PasswordLinkInfo(string State, string? Purpose = null, string? Email = null);
public sealed record PasswordLinkChange(string? Error, string? Purpose = null, string? Email = null);
public sealed record ExternalUserActivated(Guid UserId, DateTimeOffset At);
public sealed record RequestPasswordReset(string Email, int OffsetHours, string CorrelationId);
public sealed record ExpirePasswordLinkLock(Guid UserId, DateTimeOffset Until);
public sealed record PasswordChangeRequestInfo(string? IpAddress, string UserAgent, int OffsetHours, string CorrelationId);

public interface IPasswordLinkLoginAudit
{
    Task AppendAsync(IdentityAccessDbContext producer, LoginRecordEntry entry, CancellationToken ct);
}

public sealed class PasswordLinks(
    IdentityAccessDbContext db,
    IKeycloakAccounts accounts,
    IOptions<PasswordLinkOptions> options,
    IUtcClock clock,
    NotificationService notifications,
    IDbContextOutbox outbox,
    IAuditWriter audit,
    IPasswordLinkLoginAudit loginAudit,
    ILoginEventUserLookup loginUsers,
    ILogger<PasswordLinks> logger)
{
    private PasswordLinkOptions Settings => options.Value;

    public async Task<IssuedPasswordLink> IssueActivationLink(Guid userId, CancellationToken ct = default)
    {
        await LockUserAsync(userId, ct);
        var user = await db.Users.FindAsync([userId], ct)
            ?? throw new InvalidOperationException("The activation user does not exist.");
        if (user.Origin != UserOrigin.External)
            throw new InvalidOperationException("Only external accounts can be activated.");
        await EnsureAccountAsync(user, create: true, ct);
        return await IssueAsync(user, PasswordLinkPurpose.ACTIVATION, ct);
    }

    public async Task RequestResetAsync(RequestPasswordReset request, CancellationToken ct)
    {
        var normalizedEmail = request.Email.ToUpperInvariant();
        var userId = await db.Users.Where(user => user.Email.ToUpper() == normalizedEmail
            && user.Origin == UserOrigin.External && user.Status == UserStatus.Active)
            .Select(user => (Guid?)user.Id).SingleOrDefaultAsync(ct);
        if (userId is null)
        {
            logger.LogInformation("No eligible account for password recovery request {CorrelationId}.", request.CorrelationId);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockUserAsync(userId.Value, ct);
        var user = await db.Users.SingleAsync(user => user.Id == userId, ct);
        if (user.Status != UserStatus.Active || user.Origin != UserOrigin.External
            || !user.Email.Equals(request.Email, StringComparison.OrdinalIgnoreCase))
            return;

        var since = clock.UtcNow - Settings.ResetEmailWindow;
        var recentResetCount = await db.PasswordLinks.CountAsync(link => link.UserId == user.Id
            && link.Purpose == PasswordLinkPurpose.RESET && link.CreatedAt > since, ct);
        if (recentResetCount >= Settings.MaxResetLinksPerEmail)
            return;

        await EnsureAccountAsync(user, create: false, ct);
        if (user.KeycloakId is null)
        {
            logger.LogWarning("No local Keycloak account for external user {UserId}.", user.Id);
            return;
        }

        if (user.PasswordLinkLockedUntil is null && !await accounts.IsEnabledAsync(user.KeycloakId, ct))
            return;

        var issued = await IssueAsync(user, PasswordLinkPurpose.RESET, ct);
        outbox.Enroll(db);
        await notifications.EnqueuePasswordResetAsync(db, outbox, Recipient(user), issued.Url, issued.ExpiresAt,
            new(AuditChange.SystemActor, "PASSWORD_RESET", request.CorrelationId), request.OffsetHours, ct);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }

    public async Task<PasswordLinkInfo> GetAsync(string value, CancellationToken ct)
    {
        var hash = Hash(value);
        if (hash is null)
            return new(PasswordLinkState.INVALID.ToString());
        var found = await db.PasswordLinks.AsNoTracking().Where(link => link.Hash == hash)
            .Join(db.Users, link => link.UserId, user => user.Id, (link, user) => new { Link = link, User = user })
            .SingleOrDefaultAsync(ct);
        var state = found?.Link.StateAt(clock.UtcNow) ?? PasswordLinkState.INVALID;
        return found is not null && state == PasswordLinkState.VALID && found.User.Status != UserStatus.Archived
            && (found.Link.Purpose == PasswordLinkPurpose.ACTIVATION || found.User.Status == UserStatus.Active)
            ? new(state.ToString(), found.Link.Purpose.ToString(), found.User.Email)
            : new(state == PasswordLinkState.VALID ? PasswordLinkState.INVALID.ToString() : state.ToString());
    }

    public async Task<PasswordLinkChange> ChangeAsync(string value, string? password, string? confirmation,
        PasswordChangeRequestInfo request, CancellationToken ct)
    {
        var hash = Hash(value);
        var userId = hash is null ? null : await db.PasswordLinks.Where(link => link.Hash == hash)
            .Select(link => (Guid?)link.UserId).SingleOrDefaultAsync(ct);
        if (userId is not { } id)
            return new("LINK_INVALID");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockUserAsync(id, ct);
        var link = await db.PasswordLinks.SingleOrDefaultAsync(link => link.Hash == hash, ct);
        if (link is null)
            return new("LINK_INVALID");

        var user = await db.Users.SingleOrDefaultAsync(user => user.Id == id, ct);
        outbox.Enroll(db);

        var now = clock.UtcNow;
        var error = link.StateAt(now) switch
        {
            PasswordLinkState.LOCKED => "ACCOUNT_LOCKED",
            PasswordLinkState.USED => "LINK_USED",
            PasswordLinkState.EXPIRED => "LINK_EXPIRED",
            PasswordLinkState.INVALID => "LINK_INVALID",
            _ when user?.KeycloakId is null || user.Status == UserStatus.Archived
                || (link.Purpose == PasswordLinkPurpose.RESET && user.Status != UserStatus.Active) => "LINK_INVALID",
            _ when string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(confirmation) => "VALIDATION_ERROR",
            _ when !string.Equals(password, confirmation, StringComparison.Ordinal) => "PASSWORD_MISMATCH",
            _ => null
        };

        if (error is null && user!.PasswordLinkLockedUntil is null
            && !await accounts.IsEnabledAsync(user.KeycloakId!, ct))
            error = "LINK_INVALID";

        if (error is null)
        {
            var keycloakId = user!.KeycloakId!;
            var firstPassword = user.FirstPasswordAt is null && !await accounts.HasPasswordAsync(keycloakId, ct);
            error = await accounts.SetPasswordAsync(keycloakId, password!, ct);
            if (error is null)
            {
                ct = CancellationToken.None;
                await CompleteChangeAsync(user, link, firstPassword, now, request, ct);
            }
            else if (link.RecordFailure(Settings.MaxFailedAttempts))
            {
                if (user.PasswordLinkLockedUntil is not null || await accounts.IsEnabledAsync(keycloakId, ct))
                {
                    var until = now + Settings.LockDuration;
                    await accounts.SetEnabledAsync(keycloakId, false, ct);
                    user.SetPasswordLinkLock(until);
                    await outbox.ScheduleAsync(new ExpirePasswordLinkLock(user.Id, until), until);
                    await RecordLoginAsync(user, now, request, LoginResults.LockoutActivated,
                        failedAttempts: link.FailedAttempts, ct: ct);
                }
                error = "ACCOUNT_LOCKED";
            }
        }

        await RecordChangeAsync(user, link, error, request, ct);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return error is null ? new(null, link.Purpose.ToString(), user!.Email) : new(error);
    }

    public async Task ExpireLockAsync(ExpirePasswordLinkLock message, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockUserAsync(message.UserId, ct);
        var user = await db.Users.FindAsync([message.UserId], ct);
        if (user?.KeycloakId is null || user.PasswordLinkLockedUntil != message.Until)
            return;

        var now = clock.UtcNow;
        if (now < message.Until)
        {
            outbox.Enroll(db);
            await outbox.ScheduleAsync(message, message.Until);
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
            return;
        }

        if (user.Status == UserStatus.Active)
            await accounts.SetEnabledAsync(user.KeycloakId, true, ct);
        user.SetPasswordLinkLock(null);
        await RecordLoginAsync(user, now, new(null, LoginUserAgents.KeycloakEvent, 0, ""), LoginResults.Unlocked,
            cause: LoginUnlockCauses.Expiry, ct: ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task CompleteChangeAsync(User user, PasswordLink link, bool firstPassword, DateTimeOffset now,
        PasswordChangeRequestInfo request, CancellationToken ct)
    {
        var unlocked = false;
        if (user.PasswordLinkLockedUntil is not null)
        {
            try
            {
                await accounts.SetEnabledAsync(user.KeycloakId!, true, ct);
                user.SetPasswordLinkLock(null);
                unlocked = true;
            }
            catch (Exception exception)
            {
                logger.LogError("Password changed but account re-enable failed for user {UserId}: {FailureType}.",
                    user.Id, exception.GetType().Name);
            }
        }
        try
        {
            unlocked |= await accounts.ClearBruteForceAsync(user.KeycloakId!, ct);
        }
        catch (Exception exception)
        {
            logger.LogError("Password changed but brute-force reset failed for user {UserId}: {FailureType}.",
                user.Id, exception.GetType().Name);
        }
        if (unlocked)
            await RecordLoginAsync(user, now, request, LoginResults.Unlocked, cause: LoginUnlockCauses.PasswordReset, ct: ct);

        link.Consume(now);
        await SupersedeAsync(user.Id, now, link.Id, ct);
        user.RecordFirstPassword(now);
        if (firstPassword)
            await outbox.PublishAsync(new ExternalUserActivated(user.Id, now));
        else
            await notifications.EnqueuePasswordChangedAsync(db, outbox, Recipient(user), now,
                new(AuditChange.SystemActor, "PASSWORD_CHANGED", request.CorrelationId, request.IpAddress),
                request.OffsetHours, ct);
    }

    private async Task EnsureAccountAsync(User user, bool create, CancellationToken ct)
    {
        if (user.KeycloakId is not null)
            return;
        var account = await accounts.FindByEmailAsync(user.Email.ToLowerInvariant(), ct);
        if (account is null && create)
            account = await accounts.CreateAsync(user, ct);
        if (account is not null)
            user.LinkKeycloakAccount(account);
    }

    private async Task<IssuedPasswordLink> IssueAsync(User user, PasswordLinkPurpose purpose, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var value = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = now + (purpose == PasswordLinkPurpose.ACTIVATION ? Settings.ActivationValidity : Settings.ResetValidity);
        var url = new Uri(new Uri(Settings.WebAppBaseUrl.TrimEnd('/') + "/", UriKind.Absolute),
            $"cambiar-contrasena/{value}").AbsoluteUri;
        await SupersedeAsync(user.Id, now, null, ct);
        db.PasswordLinks.Add(new PasswordLink(user.Id, purpose, Hash(value)!, now, expires));
        await db.SaveChangesAsync(ct);
        return new(url, expires);
    }

    private async Task SupersedeAsync(Guid userId, DateTimeOffset now, Guid? except, CancellationToken ct)
    {
        var unused = await db.PasswordLinks.Where(link => link.UserId == userId
            && link.Id != except && link.UsedAt == null && link.SupersededAt == null).ToListAsync(ct);
        foreach (var older in unused)
            older.Supersede(now);
    }

    private Task LockUserAsync(Guid userId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Password link writes require the caller's database transaction.");
        var resource = $"accessqr-password-link:{userId:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=15000;
            IF @result < 0 THROW 50001, 'Password link account lock unavailable.', 1;
            """, ct);
    }

    private async Task RecordChangeAsync(User? user, PasswordLink link, string? error,
        PasswordChangeRequestInfo request, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        try
        {
            audit.Append(db, new AuditChange(user?.Id.ToString() ?? AuditChange.SystemActor, "Cambio de contraseña",
                "User", user?.Id.ToString() ?? "unknown", null, JsonSerializer.Serialize(new
                {
                    userId = user?.Id,
                    email = user?.Email,
                    purpose = link.Purpose.ToString(),
                    result = error is null ? "SUCCESS" : "FAILED",
                    reason = error,
                    browser = request.UserAgent
                }), request.IpAddress, request.CorrelationId));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            foreach (var pending in db.ChangeTracker.Entries<AuditRecord>().Where(item => item.State == EntityState.Added))
                pending.State = EntityState.Detached;
            logger.LogError("Password change audit failed for request {CorrelationId}: {FailureType}.",
                request.CorrelationId, exception.GetType().Name);
        }
    }

    private async Task RecordLoginAsync(User user, DateTimeOffset when, PasswordChangeRequestInfo request,
        string result, int? failedAttempts = null, string? cause = null, CancellationToken ct = default)
    {
        try
        {
            var identity = await loginUsers.FindAsync(user.KeycloakId, user.Email, ct);
            await loginAudit.AppendAsync(db, new LoginRecordEntry(null, "accessqr-webapp", user.Id, user.Email, [],
                LoginPlatforms.WebApp, AuthenticationMethods.ExternalCredentials, identity?.Company ?? "", when,
                request.IpAddress, result, request.UserAgent, FailedAttempts: failedAttempts, UnlockCause: cause), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Password link login audit failed for user {UserId}: {FailureType}.",
                user.Id, exception.GetType().Name);
        }
    }

    private static PasswordEmailRecipient Recipient(User user) => new(user.Id, user.Email, user.GivenName, user.Surname);

    private static string? Hash(string value) =>
        value.Length == 43 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value))) : null;
}

public static class RequestPasswordResetHandler
{
    [NonTransactional]
    public static Task Handle(RequestPasswordReset message, PasswordLinks links, CancellationToken ct) =>
        links.RequestResetAsync(message, ct);
}

public static class ExpirePasswordLinkLockHandler
{
    [NonTransactional]
    public static Task Handle(ExpirePasswordLinkLock message, PasswordLinks links, CancellationToken ct) =>
        links.ExpireLockAsync(message, ct);
}
