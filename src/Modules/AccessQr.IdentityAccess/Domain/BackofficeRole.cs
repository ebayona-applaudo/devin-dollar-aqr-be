using AccessQr.SharedKernel.Domain;

namespace AccessQr.IdentityAccess.Domain;

public enum RoleStatus
{
    Active,
    Inactive
}

public sealed class BackofficeRole : Entity
{
    private BackofficeRole()
    {
    }

    public BackofficeRole(string name, string description, RoleStatus status, bool isProtected, DateTimeOffset createdAt,
        DateTimeOffset? updatedAt = null, DateTimeOffset? archivedAt = null)
    {
        Name = name;
        Description = description;
        Status = status;
        IsProtected = isProtected;
        CreatedAt = createdAt.ToUniversalTime();
        UpdatedAt = (updatedAt ?? createdAt).ToUniversalTime();
        ArchivedAt = archivedAt?.ToUniversalTime();
    }

    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public RoleStatus Status { get; private set; }
    public bool IsProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public int Version { get; private set; } = 1;

    public void Edit(string name, string description, DateTimeOffset updatedAt)
    {
        Name = name;
        Description = description;
        UpdatedAt = updatedAt.ToUniversalTime();
        Version++;
    }
}
