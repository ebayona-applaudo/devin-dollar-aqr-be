using AccessQr.IdentityAccess.Queries;
using AccessQr.Notifications;
using AccessQr.SharedKernel.Persistence;

namespace AccessQr.Api.Configuration;

public sealed class SystemAdministratorRecipients(ActiveSystemAdministratorEmails query) : ISystemAdministratorRecipients
{
    public async Task<IReadOnlyList<string>> ResolveAsync(ModuleDbContext producer, CancellationToken cancellationToken) =>
        await query.ResolveAsync(producer, cancellationToken);
}
