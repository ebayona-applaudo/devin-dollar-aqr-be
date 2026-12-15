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
    public static readonly TimeSpan FailureHistoryWindow = FailureResetTime * (FailureLimit - 1);

    private readonly Dictionary<string, AttemptHistory> _histories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastLogins = new(StringComparer.Ordinal);

    public void Reset(string? keycloakUserId, DateTimeOffset occurred)
    {
        if (keycloakUserId is null)
            return;

        _lastLogins[keycloakUserId] = occurred;
        if (_histories.TryGetValue(keycloakUserId, out var history))
        {
            while (history.Lifecycle.TryPeek(out var transition) && transition.OccurredAtUtc <= occurred)
                history.Lifecycle.Dequeue();
            history.Reset();
        }
    }

    public async Task TrackFailureAsync(string keycloakUserId, LoginRecordEntry failure, bool recordLock,
        CancellationToken cancellationToken)
    {
        if (!_histories.TryGetValue(keycloakUserId, out var history))
        {
            var lastLogin = _lastLogins.GetValueOrDefault(keycloakUserId);
            var lifecycle = await db.LoginRecords.AsNoTracking()
                .Where(record => record.ClientId == failure.ClientId
                    && record.UserId == failure.UserId
                    && (failure.UserId != null || record.Email == failure.Email)
                    && (record.Result == LoginResults.LockoutActivated
                        || (record.Result == LoginResults.Unlocked && record.UnlockCause == LoginUnlockCauses.PasswordReset))
                    && record.OccurredAtUtc > lastLogin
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
            if (transition.Result == LoginResults.LockoutActivated)
            {
                history.LastFailure = transition.OccurredAtUtc;
                history.ReachedLimit = true;
                history.BlockedUntil = BlockedUntil(transition.OccurredAtUtc);
            }
            else
            {
                history.Reset();
            }
        }

        if (occurred < history.BlockedUntil)
            return;

        if (occurred - history.LastFailure > FailureResetTime)
            history.Reset();

        if (!history.Failures.Add(failure.KeycloakEventId!))
            return;

        history.LastFailure = occurred;
        if (!history.ReachedLimit && history.Failures.Count < FailureLimit)
            return;

        var expiresAt = occurred + lockoutDuration;
        history.ReachedLimit = true;
        history.BlockedUntil = BlockedUntil(occurred);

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

    private DateTimeOffset BlockedUntil(DateTimeOffset occurred) =>
        DateTimeOffset.FromUnixTimeSeconds(occurred.ToUnixTimeSeconds()) + lockoutDuration;

    private sealed record LifecycleEvent(string Result, DateTimeOffset OccurredAtUtc);

    private sealed class AttemptHistory(Queue<LifecycleEvent> lifecycle)
    {
        public Queue<LifecycleEvent> Lifecycle { get; } = lifecycle;
        public HashSet<string> Failures { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset LastFailure { get; set; }
        public bool ReachedLimit { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }

        public void Reset()
        {
            Failures.Clear();
            LastFailure = default;
            ReachedLimit = false;
            BlockedUntil = default;
        }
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
