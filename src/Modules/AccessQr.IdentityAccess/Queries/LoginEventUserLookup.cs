using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Roles;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Queries;

public sealed class LoginEventUserLookup(
    IdentityAccessDbContext db,
    IWebAppRoleResolver webAppRoles) : ILoginEventUserLookup
{
    public async Task<LoginEventUserMatch?> FindAsync(
        string? keycloakUserId,
        string? email,
        CancellationToken cancellationToken = default)
    {
        User? user = null;
        if (!string.IsNullOrWhiteSpace(keycloakUserId))
        {
            var subject = keycloakUserId.Trim();
            user = await db.Users.AsNoTracking()
                .SingleOrDefaultAsync(u => u.KeycloakId == subject, cancellationToken);
        }

        if (user is null && !string.IsNullOrWhiteSpace(email))
        {
            var normalizedEmail = email.Trim();
            user = await db.Users.AsNoTracking()
                .SingleOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);
        }

        if (user is null)
            return null;

        var company = user.Origin == UserOrigin.Dollarcity
            ? "Dollarcity"
            : ((await webAppRoles.ResolveAsync(user.Id, cancellationToken)).TenantName ?? string.Empty);

        return new LoginEventUserMatch(user.Id, company, user.Email);
    }
}
