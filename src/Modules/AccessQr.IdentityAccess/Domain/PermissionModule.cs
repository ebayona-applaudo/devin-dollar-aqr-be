using AccessQr.SharedKernel.Domain;

namespace AccessQr.IdentityAccess.Domain;

public sealed class PermissionModule(string code, string name, int order) : Entity
{
    public string Code { get; private set; } = code;
    public string Name { get; private set; } = name;
    public int Order { get; private set; } = order;
}

public sealed class Permission(Guid moduleId, string action, string label, int order, string? requiredAction,
    string description = "", string? group = null) : Entity
{
    public Guid ModuleId { get; private set; } = moduleId;
    public string Action { get; private set; } = action;
    public string Label { get; private set; } = label;
    public int Order { get; private set; } = order;
    public string? RequiredAction { get; private set; } = requiredAction;
    public string Description { get; private set; } = description;
    public string? Group { get; private set; } = group;
    public PermissionModule Module { get; private set; } = null!;
}

public sealed class RolePermission(Guid roleId, Guid permissionId)
{
    public Guid RoleId { get; private set; } = roleId;
    public Guid PermissionId { get; private set; } = permissionId;
    public Permission Permission { get; private set; } = null!;
}
