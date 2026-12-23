using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AccessQr.IdentityAccess.Commands;

public sealed record CreateBackofficeUserRequest(string? Email, Guid[]? RoleIds);

public sealed class UserRegistrationException(string code) : ApiException
{
    public string Code { get; } = code;
}

public sealed class RegisterBackofficeUser(IdentityAccessDbContext db, ICorporateDirectory directory,
    IOptions<DirectoryOptions> options, IBusinessCodeGenerator businessCodes, IAuditWriter audit,
    IUtcClock clock, PermissionCacheEviction cacheEviction)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<UserListItem> ExecuteAsync(CreateBackofficeUserRequest request, Guid actor, string? ip,
        string correlationId, CancellationToken cancellationToken)
    {
        var english = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        var email = request.Email?.Trim() ?? "";
        if (email.Length > 256 || email.Any(char.IsWhiteSpace) || !MailAddress.TryCreate(email, out var address) ||
            address.Address != email || !address.Host.Contains('.'))
            throw ListParameters.Invalid("email", english ? "The email address is invalid." : "El correo ingresado no es válido.");

        var roleIds = request.RoleIds?.Distinct().ToArray() ?? [];
        if (roleIds.Length == 0)
            throw ListParameters.Invalid("roleIds", english ? "Select at least one role." : "Seleccione al menos un rol.");

        var roles = await db.BackofficeRoles.AsNoTracking()
            .Where(role => roleIds.Contains(role.Id) && role.Status == RoleStatus.Active && role.ArchivedAt == null)
            .OrderBy(role => role.Name).ThenBy(role => role.Id)
            .ToArrayAsync(cancellationToken);
        if (roles.Length != roleIds.Length)
            throw new ResourceNotFoundException("ROLE_NOT_FOUND_OR_INACTIVE");

        var employee = await directory.FindByEmailAsync(email, cancellationToken) switch
        {
            DirectoryLookupResult.Found { User.AccountEnabled: true } found => found.User,
            DirectoryLookupResult.Unavailable { Reason: DirectoryUnavailableReason.Timeout } =>
                throw new UserRegistrationException("AD_TIMEOUT"),
            DirectoryLookupResult.Unavailable => throw new UserRegistrationException("AD_SERVICE_UNAVAILABLE"),
            _ => throw new ResourceNotFoundException("AD_EMPLOYEE_NOT_FOUND")
        };
        var directoryEmail = employee.Mail ?? employee.UserPrincipalName;
        if (!options.Value.IsEmployeeEmail(directoryEmail))
            throw new ResourceNotFoundException("AD_EMPLOYEE_NOT_FOUND");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.FromSql($"""
            SELECT * FROM [identity_access].[Users] WITH (UPDLOCK)
            WHERE [Email] COLLATE Latin1_General_100_CI_AS = {directoryEmail}
            """).SingleOrDefaultAsync(cancellationToken);
        if (user is not null)
        {
            await db.Entry(user).Collection(account => account.Roles).LoadAsync(cancellationToken);
            if (user.Roles.Count != 0)
                throw new UserRegistrationException("EMAIL_ALREADY_EXISTS");
        }

        var now = clock.UtcNow;
        var businessCode = user?.BusinessCode ??
            await businessCodes.NextAsync(BusinessCodeKind.BackofficeUser, cancellationToken: cancellationToken);
        var givenName = employee.GivenName ?? "";
        var surname = employee.Surname ?? "";
        if (user is null)
        {
            user = new User(directoryEmail, givenName, surname, employee.Department, UserOrigin.Dollarcity,
                UserStatus.Active, businessCode, now);
            db.Users.Add(user);
        }
        else
        {
            user.ActivateForBackoffice(directoryEmail, givenName, surname, employee.Department, businessCode, now);
        }
        foreach (var role in roles)
            user.AssignRole(role);

        var assignedRoles = roles.Select(role => new UserListRole(role.Id, role.Name)).ToArray();
        audit.Append(db, new AuditChange(actor.ToString(), "Crear usuario", nameof(User), user.Id.ToString(), null,
            JsonSerializer.Serialize(new { user.Email, Roles = assignedRoles }, Json), ip, correlationId));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains("IX_Users_Email", StringComparison.Ordinal))
        {
            throw new UserRegistrationException("EMAIL_ALREADY_EXISTS");
        }
        await transaction.CommitAsync(cancellationToken);
        await cacheEviction.EvictAsync(new PermissionChange.User(user.Id));

        return new UserListItem(user.Id, user.BusinessCode, user.Email, user.GivenName, user.Surname,
            user.Department, "ACTIVE", user.ArchivedAt, assignedRoles, user.CreatedAt, user.UpdatedAt,
            roles.Any(role => role.Name == ActiveSystemAdministrators.RoleName));
    }
}
