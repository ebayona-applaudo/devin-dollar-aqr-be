namespace AccessQr.IdentityAccess.Roles;

public static class WebAppRoleCodes
{
    public const string BuildingAdmin = "BUILDING_ADMIN";
    public const string TenantAdmin = "TENANT_ADMIN";
    public const string Host = "HOST";
    public const string DollarcityHost = "DC_HOST";
    public const string Approver = "APPROVER";
}

public static class WebAppRoleNames
{
    public const string BuildingAdmin = "Administrador de edificio";
    public const string TenantAdmin = "Administrador de inquilino";
    public const string Host = "Anfitrión";
    public const string DollarcityHost = "Anfitrión Dollarcity";
    public const string Approver = "Aprobador";
}

public sealed record WebAppRoleAssignment(string Code, string DisplayName);

public sealed record WebAppRoleResolution(
    IReadOnlyList<WebAppRoleAssignment> Roles,
    string? TenantName = null)
{
    public static readonly WebAppRoleResolution Empty = new([], null);
}

public interface IWebAppRoleResolver
{
    Task<WebAppRoleResolution> ResolveAsync(Guid userId, CancellationToken cancellationToken = default);
}

public sealed class EmptyWebAppRoleResolver : IWebAppRoleResolver
{
    public Task<WebAppRoleResolution> ResolveAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(WebAppRoleResolution.Empty);
}
