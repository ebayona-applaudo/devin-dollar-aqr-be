using AccessQr.SharedKernel.Domain;

namespace AccessQr.IdentityAccess.Domain;

public enum PasswordLinkPurpose { ACTIVATION, RESET }

public enum PasswordLinkState { INVALID, LOCKED, USED, EXPIRED, VALID }

public sealed class PasswordLink : Entity
{
    private PasswordLink() { }

    internal PasswordLink(Guid userId, PasswordLinkPurpose purpose, string hash, DateTimeOffset createdAt,
        DateTimeOffset expiresAt)
    {
        UserId = userId;
        Purpose = purpose;
        Hash = hash;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
    }

    public Guid UserId { get; private set; }
    public PasswordLinkPurpose Purpose { get; private set; }
    public string Hash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? UsedAt { get; private set; }
    public DateTimeOffset? SupersededAt { get; private set; }
    public int FailedAttempts { get; private set; }
    public bool Locked { get; private set; }

    internal PasswordLinkState StateAt(DateTimeOffset now) =>
        SupersededAt is not null ? PasswordLinkState.INVALID
        : Locked ? PasswordLinkState.LOCKED
        : UsedAt is not null ? PasswordLinkState.USED
        : now >= ExpiresAt ? PasswordLinkState.EXPIRED
        : PasswordLinkState.VALID;

    internal void Supersede(DateTimeOffset at) => SupersededAt ??= at;
    internal void Consume(DateTimeOffset at) => UsedAt = at;

    internal bool RecordFailure(int limit) => Locked = ++FailedAttempts >= limit;
}
