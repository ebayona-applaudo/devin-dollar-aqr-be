using AccessQr.SharedKernel.Domain;

namespace AccessQr.IdentityAccess.Domain;

public enum UserOrigin
{
    Dollarcity,
    External
}

public enum UserStatus
{
    Active,
    Inactive,
    Archived
}

public sealed class User : Entity
{
    private readonly List<UserRole> _roles = [];

    private User()
    {
    }

    public User(string email, string givenName, string surname, string? department, UserOrigin origin,
        UserStatus status, string? businessCode = null, DateTimeOffset createdAt = default,
        DateTimeOffset? updatedAt = null, DateTimeOffset? archivedAt = null)
    {
        Email = email;
        GivenName = givenName;
        Surname = surname;
        Department = department;
        Origin = origin;
        Status = status;
        BusinessCode = businessCode;
        CreatedAt = createdAt.ToUniversalTime();
        UpdatedAt = (updatedAt ?? createdAt).ToUniversalTime();
        ArchivedAt = archivedAt?.ToUniversalTime();
    }

    public string Email { get; private set; } = string.Empty;
    public string? BusinessCode { get; private set; }
    public string GivenName { get; private set; } = string.Empty;
    public string Surname { get; private set; } = string.Empty;
    public string? Department { get; private set; }
    public UserOrigin Origin { get; private set; }
    public UserStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public string? KeycloakId { get; private set; }
    public DateTimeOffset? LastLoginAt { get; private set; }
    public DateTimeOffset? FirstPasswordAt { get; private set; }
    public DateTimeOffset? PasswordLinkLockedUntil { get; private set; }
    public IReadOnlyCollection<UserRole> Roles => _roles;

    public static User ProvisionDollarcityEmployee(string email, string givenName, string surname, DateTimeOffset createdAt) =>
        new(email, givenName, surname, null, UserOrigin.Dollarcity, UserStatus.Active, createdAt: createdAt);

    public void AssignRole(BackofficeRole role)
    {
        if (_roles.All(link => link.RoleId != role.Id))
            _roles.Add(new UserRole(Id, role.Id));
    }

    internal void ActivateForBackoffice(string email, string givenName, string surname, string? department,
        string businessCode, DateTimeOffset updatedAt)
    {
        Email = email;
        GivenName = givenName;
        Surname = surname;
        Department = department;
        BusinessCode = businessCode;
        Status = UserStatus.Active;
        ArchivedAt = null;
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    public void RecordSignIn(string keycloakId, DateTimeOffset signedInAt)
    {
        KeycloakId = keycloakId;
        LastLoginAt = signedInAt;
    }

    internal void LinkKeycloakAccount(string keycloakId) => KeycloakId = keycloakId;

    internal void RecordFirstPassword(DateTimeOffset at) => FirstPasswordAt ??= at;

    internal void SetPasswordLinkLock(DateTimeOffset? until) => PasswordLinkLockedUntil = until;
}

public sealed class UserRole(Guid userId, Guid roleId)
{
    public Guid UserId { get; private set; } = userId;
    public Guid RoleId { get; private set; } = roleId;
}
