using System.Security.Cryptography;
using System.Text;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Audit.Commands;

internal sealed class KeycloakLockoutAudit(AuditDbContext db, IDbContextOutbox outbox, TimeSpan lockoutDuration)
{
    public const int FailureLimit = 7;
    public static readonly TimeSpan FailureResetTime = TimeSpan.FromHours(12);

    private readonly Dictionary<string, AttemptHistory> _histories = new(StringComparer.Ordinal);

    public void Reset(string? keycloakUserId)
    {
        if (keycloakUserId is not null && _histories.TryGetValue(keycloakUserId, out var history))
        {
            history.Failures.Clear();
            history.BlockedUntil = default;
        }
    }

    public async Task TrackFailureAsync(string keycloakUserId, LoginRecordEntry failure, bool recordLock,
        CancellationToken cancellationToken)
    {
        if (!_histories.TryGetValue(keycloakUserId, out var history))
        {
            var lifecycle = await db.LoginRecords.AsNoTracking()
                .Where(record => record.ClientId == failure.ClientId
                    && record.UserId == failure.UserId
                    && (failure.UserId != null || record.Email == failure.Email)
                    && (record.Result == LoginResults.LockoutActivated || record.Result == LoginResults.Unlocked)
                    && record.OccurredAtUtc >= failure.OccurredAtUtc - lockoutDuration)
                .OrderBy(record => record.OccurredAtUtc)
                .Select(record => new LifecycleEvent(record.Result, record.OccurredAtUtc))
                .ToListAsync(cancellationToken);
            history = new AttemptHistory(new Queue<LifecycleEvent>(lifecycle));
            _histories.Add(keycloakUserId, history);
        }

        var occurred = failure.OccurredAtUtc;
        while (history.Lifecycle.TryPeek(out var transition) && transition.OccurredAtUtc <= occurred)
        {
            history.Lifecycle.Dequeue();
            history.Failures.Clear();
            history.BlockedUntil = transition.Result == LoginResults.LockoutActivated
                ? transition.OccurredAtUtc + lockoutDuration
                : transition.OccurredAtUtc;
        }

        if (occurred < history.BlockedUntil
            || !history.Failures.TryAdd(failure.KeycloakEventId!, occurred))
            return;

        foreach (var staleEvent in history.Failures.Where(item => occurred - item.Value > FailureResetTime).ToArray())
            history.Failures.Remove(staleEvent.Key);

        if (history.Failures.Count < FailureLimit)
            return;

        var expiresAt = occurred + lockoutDuration;
        history.Failures.Clear();
        history.BlockedUntil = expiresAt;

        if (!recordLock)
            return;

        var lockEventId = "lockout:" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(failure.KeycloakEventId!)));
        if (await db.LoginRecords.AnyAsync(record => record.KeycloakEventId == lockEventId, cancellationToken))
            return;

        var locked = new LoginRecord(failure with
        {
            Result = LoginResults.LockoutActivated,
            FailedAttempts = FailureLimit,
            KeycloakEventId = lockEventId
        });
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.LoginRecords.Add(locked);
        outbox.Enroll(db);
        await outbox.ScheduleAsync(new RecordExpiredLoginLockout(locked.Id, expiresAt), expiresAt);
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
    }

    private sealed record LifecycleEvent(string Result, DateTimeOffset OccurredAtUtc);

    private sealed class AttemptHistory(Queue<LifecycleEvent> lifecycle)
    {
        public Queue<LifecycleEvent> Lifecycle { get; } = lifecycle;
        public Dictionary<string, DateTimeOffset> Failures { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset BlockedUntil { get; set; }
    }
}

public sealed record RecordExpiredLoginLockout(Guid LockRecordId, DateTimeOffset ExpiresAtUtc);

public static class RecordExpiredLoginLockoutHandler
{
    public static async Task Handle(RecordExpiredLoginLockout message, AuditDbContext db,
        ILoginRecordWriter records, CancellationToken cancellationToken)
    {
        var locked = await db.LoginRecords.AsNoTracking()
            .SingleOrDefaultAsync(record => record.Id == message.LockRecordId
                && record.Result == LoginResults.LockoutActivated, cancellationToken);
        if (locked is null)
            return;

        if (locked.UserId is not null && await db.LoginRecords.AnyAsync(record =>
            record.UserId == locked.UserId
            && record.ClientId == locked.ClientId
            && record.Result == LoginResults.Unlocked
            && record.UnlockCause == LoginUnlockCauses.PasswordReset
            && record.OccurredAtUtc >= locked.OccurredAtUtc
            && record.OccurredAtUtc <= message.ExpiresAtUtc, cancellationToken))
            return;

        await records.RecordAsync(new LoginRecordEntry(
            null, locked.ClientId, locked.UserId, locked.Email, [], locked.Platform, locked.AuthenticationMethod,
            locked.Company, message.ExpiresAtUtc, null, LoginResults.Unlocked, LoginUserAgents.KeycloakEvent,
            KeycloakEventId: $"lockout-expiry:{locked.Id:N}", UnlockCause: LoginUnlockCauses.Expiry),
            cancellationToken);
    }
}
