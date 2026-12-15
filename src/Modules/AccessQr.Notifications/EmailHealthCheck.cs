using AccessQr.Notifications.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AccessQr.Notifications;

public sealed class EmailHealthCheck(NotificationsContextFactory contexts) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        await using var db = contexts.Create();
        return await db.EmailOutages.AnyAsync(outage => outage.AlertedAt != null, cancellationToken)
            ? HealthCheckResult.Degraded("El servicio de correo electrónico no está disponible.")
            : HealthCheckResult.Healthy();
    }
}
