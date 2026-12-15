using AccessQr.IdentityAccess.Queries;
using AccessQr.Notifications;
using AccessQr.SharedKernel.Persistence;

namespace AccessQr.Api.Configuration;

public sealed class SystemAdministratorRecipients(ActiveSystemAdministrators query) : ISystemAdministratorRecipients
{
    public async Task<IReadOnlyList<SystemAdministratorRecipient>> ResolveAsync(ModuleDbContext producer,
        CancellationToken cancellationToken) =>
        (await query.ResolveAsync(producer, cancellationToken))
            .Select(user => new SystemAdministratorRecipient(user.Email, user.GivenName)).ToArray();
}
