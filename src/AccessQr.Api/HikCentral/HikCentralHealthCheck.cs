using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AccessQr.Api.HikCentral;

internal sealed class HikCentralHealthCheck(IHikCentralClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await client.GetVersionAsync(cancellationToken: cancellationToken) is HikCentralResult<HikCentralVersion>.Success
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded();
}
