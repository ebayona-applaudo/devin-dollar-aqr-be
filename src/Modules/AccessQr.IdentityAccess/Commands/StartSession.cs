using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using System.Text.Json;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AccessQr.IdentityAccess.Commands;

public sealed record SessionIdentity(string? Subject, string? Email, string? GivenName, string? Surname);

public sealed record SessionRequest(string? IpAddress, string CorrelationId);

public sealed record SessionUser(Guid Id, string Email, string GivenName, string Surname);

public sealed class StartSession(IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock,
    ILogger<StartSession> logger)
{
    public async Task<SessionUser> HandleAsync(SessionIdentity identity, SessionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity.Subject) || string.IsNullOrWhiteSpace(identity.Email))
            throw new UnauthenticatedException();

        var email = identity.Email.Trim();
        try
        {
            try
            {
                return await ResolveAsync(identity.Subject, email, identity, request, cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
            {
                db.ChangeTracker.Clear();
                return await ResolveAsync(identity.Subject, email, identity, request, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is SqlException || exception.InnerException is SqlException)
        {
            logger.LogError(exception, "User resolution for {Email} failed because the database is unavailable.", email);
            throw new ServiceUnavailableException("USER_RESOLUTION_UNAVAILABLE");
        }
    }

    private async Task<SessionUser> ResolveAsync(string subject, string email, SessionIdentity identity,
        SessionRequest request, CancellationToken cancellationToken)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.KeycloakId == subject, cancellationToken)
            ?? await db.Users.SingleOrDefaultAsync(u => u.Email == email, cancellationToken);
        if (user is null)
        {
            user = User.ProvisionDollarcityEmployee(email, identity.GivenName ?? string.Empty, identity.Surname ?? string.Empty);
            db.Users.Add(user);
            Audit("provision", user, null, JsonSerializer.Serialize(new { user.Email, user.Origin, user.Status }));
        }

        if (user.KeycloakId != subject)
            Audit("link-keycloak", user, JsonSerializer.Serialize(user.KeycloakId), JsonSerializer.Serialize(subject));

        user.RecordSignIn(subject, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        return new SessionUser(user.Id, user.Email, user.GivenName, user.Surname);

        void Audit(string action, User target, string? before, string after) =>
            audit.Append(db, new AuditChange(subject, action, nameof(User), target.Id.ToString(), before, after,
                request.IpAddress, request.CorrelationId));
    }
}
