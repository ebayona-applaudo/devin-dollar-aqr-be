using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;

namespace AccessQr.Api.Configuration;

internal sealed class AreaSeedStartup(IServiceScopeFactory scopes, IConfiguration configuration) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var path = configuration["Areas:SeedFile"];
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Areas:SeedFile must be configured.");

        await using var scope = scopes.CreateAsyncScope();
        await AreaSeed.ApplyAsync(Path.GetFullPath(path, AppContext.BaseDirectory),
            scope.ServiceProvider.GetRequiredService<CatalogsDbContext>(),
            scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>(), cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
