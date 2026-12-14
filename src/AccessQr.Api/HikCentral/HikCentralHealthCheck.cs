using AccessQr.Api.Configuration;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.HikCentral;

internal sealed class HikCentralHealthCheck(IHikCentralClient client, IOptions<HikCentralOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Value.HealthCheckTimeout);
        try
        {
            return await client.GetVersionAsync(cancellationToken: deadline.Token) is HikCentralResult<HikCentralVersion>.Success
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Degraded();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Degraded("The HikCentral health check timed out.");
        }
    }
}
