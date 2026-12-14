using AccessQr.Api.Configuration;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.HikCentral;

internal sealed class HikCentralHealthCheck(
    IServiceScopeFactory scopes, IOptions<HikCentralOptions> options, TimeProvider clock) : IHealthCheck
{
    private readonly object _gate = new();
    private Task<(HealthCheckResult Result, long CompletedAt)>? _probe;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<(HealthCheckResult Result, long CompletedAt)> probe;
        lock (_gate)
        {
            if (_probe is null || (_probe.IsCompleted && (!_probe.IsCompletedSuccessfully
                || clock.GetElapsedTime(_probe.Result.CompletedAt) >= options.Value.HealthCheckCacheDuration)))
                _probe = RefreshAsync();
            probe = _probe;
        }
        return (await probe.WaitAsync(cancellationToken)).Result;
    }

    private async Task<(HealthCheckResult Result, long CompletedAt)> RefreshAsync() =>
        (await ProbeAsync(), clock.GetTimestamp());

    private async Task<HealthCheckResult> ProbeAsync()
    {
        using var deadline = new CancellationTokenSource(options.Value.HealthCheckTimeout, clock);
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IHikCentralClient>();
        try
        {
            return await client.GetVersionAsync(cancellationToken: deadline.Token) is HikCentralResult<HikCentralVersion>.Success
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Degraded();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return HealthCheckResult.Degraded("The HikCentral health check timed out.");
        }
    }
}
