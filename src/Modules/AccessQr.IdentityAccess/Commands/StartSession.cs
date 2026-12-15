using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Roles;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AccessQr.IdentityAccess.Commands;

public sealed record SessionIdentity(
    string? Subject,
    string? Email,
    string? GivenName,
    string? Surname,
    string? SessionId = null,
    string? AuthorizedParty = null,
    IReadOnlyList<string>? Audiences = null,
    string? IdentityProvider = null);

public sealed record SessionRequest(string? IpAddress, string CorrelationId, string? UserAgent = null);

public sealed record SessionUser(Guid Id, string Email, string GivenName, string Surname);

public sealed class StartSession(
    IdentityAccessDbContext db,
    IAuditWriter audit,
    ILoginRecordWriter loginRecords,
    GetEffectivePermissions effectivePermissions,
    LoginPlatformResolver platformResolver,
    IWebAppRoleResolver webAppRoles,
    IUtcClock clock,
    ILogger<StartSession> logger)
{
    public async Task<SessionUser> HandleAsync(SessionIdentity identity, SessionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity.Subject) || string.IsNullOrWhiteSpace(identity.Email))
            throw new UnauthenticatedException();

        var email = identity.Email.Trim();
        var signedInAt = clock.UtcNow;
        User user;
        try
        {
            try
            {
                user = await ResolveAsync(identity.Subject, email, identity, request, signedInAt, cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
            {
                db.ChangeTracker.Clear();
                user = await ResolveAsync(identity.Subject, email, identity, request, signedInAt, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is SqlException || exception.InnerException is SqlException)
        {
            logger.LogError(exception, "User resolution for {Email} failed because the database is unavailable.", email);
            throw new ServiceUnavailableException("USER_RESOLUTION_UNAVAILABLE");
        }

        await TryRecordSignInAsync(user, identity, request, signedInAt, CancellationToken.None);
        return new SessionUser(user.Id, user.Email, user.GivenName, user.Surname);
    }

    private async Task<User> ResolveAsync(string subject, string email, SessionIdentity identity,
        SessionRequest request, DateTimeOffset signedInAt, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.Roles).SingleOrDefaultAsync(u => u.KeycloakId == subject, cancellationToken)
            ?? await db.Users.Include(u => u.Roles).SingleOrDefaultAsync(u => u.Email == email, cancellationToken);
        if (user is null)
        {
            user = User.ProvisionDollarcityEmployee(email, identity.GivenName ?? string.Empty,
                identity.Surname ?? string.Empty, signedInAt);
            db.Users.Add(user);
            Audit("provision", user, null, JsonSerializer.Serialize(new { user.Email, user.Origin, user.Status }));
        }

        if (user.KeycloakId != subject)
            Audit("link-keycloak", user, JsonSerializer.Serialize(user.KeycloakId), JsonSerializer.Serialize(subject));

        user.RecordSignIn(subject, signedInAt);
        await db.SaveChangesAsync(cancellationToken);
        return user;

        void Audit(string action, User target, string? before, string after) =>
            audit.Append(db, new AuditChange(subject, action, nameof(User), target.Id.ToString(), before, after,
                request.IpAddress, request.CorrelationId));
    }

    private async Task TryRecordSignInAsync(User user, SessionIdentity identity, SessionRequest request,
        DateTimeOffset signedInAt, CancellationToken cancellationToken)
    {
        try
        {
            var platform = platformResolver.ResolvePlatform(identity.AuthorizedParty, identity.Audiences);
            var authMethod = LoginPlatformResolver.ResolveAuthenticationMethod(identity.IdentityProvider);
            var clientId = !string.IsNullOrWhiteSpace(identity.AuthorizedParty)
                ? identity.AuthorizedParty.Trim()
                : platform;
            var ipAddress = string.IsNullOrWhiteSpace(request.IpAddress) ? "unknown" : request.IpAddress.Trim();

            IReadOnlyList<string> roles;
            string company;
            var result = LoginResults.Success;
            if (string.Equals(platform, LoginPlatforms.WebApp, StringComparison.Ordinal))
            {
                var resolution = await webAppRoles.ResolveAsync(user.Id, cancellationToken);
                roles = resolution.Roles
                    .Select(role => role.DisplayName)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
                company = user.Origin == UserOrigin.Dollarcity
                    ? "Dollarcity"
                    : (resolution.TenantName ?? string.Empty);
            }
            else
            {
                var snapshot = await effectivePermissions.HandleAsync(identity.Subject, identity.Email, cancellationToken);
                if (snapshot.Permissions.Count == 0)
                    result = LoginResults.NoPermissions;

                var roleIds = user.Roles.Select(link => link.RoleId).ToArray();
                roles = roleIds.Length == 0
                    ? []
                    : await db.BackofficeRoles.AsNoTracking()
                        .Where(role => roleIds.Contains(role.Id))
                        .OrderBy(role => role.Name)
                        .Select(role => role.Name)
                        .ToArrayAsync(cancellationToken);
                company = string.Empty;
            }

            var entry = new LoginRecordEntry(
                identity.SessionId,
                clientId,
                user.Id,
                user.Email,
                roles,
                platform,
                authMethod,
                company,
                signedInAt,
                ipAddress,
                result,
                LoginUserAgents.Normalize(request.UserAgent));

            await loginRecords.RecordAsync(entry, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(exception,
                "Failed to record sign-in for user {UserId} ({Email}) on session {SessionId}.",
                user.Id, user.Email, identity.SessionId);
        }
    }
}
