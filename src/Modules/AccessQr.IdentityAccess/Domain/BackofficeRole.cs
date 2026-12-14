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

    public BackofficeRole(string name, string description, RoleStatus status, bool isProtected)
    {
        Name = name;
        Description = description;
        Status = status;
        IsProtected = isProtected;
    }

    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public RoleStatus Status { get; private set; }
    public bool IsProtected { get; private set; }
}
