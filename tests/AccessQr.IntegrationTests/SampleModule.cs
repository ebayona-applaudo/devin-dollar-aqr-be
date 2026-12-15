using System.Text.Json;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace AccessQr.IntegrationTests;

public sealed class SampleDbContext(DbContextOptions<SampleDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "samples";
    public DbSet<SampleEntity> Entities => Set<SampleEntity>();
    public DbSet<ExportSample> ExportSamples => Set<ExportSample>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.AddInterceptors(SlowQueryInterceptor.Instance);
    }
}

public sealed class SampleEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed record RenameSample(Guid Id, string Name, bool RollBack);
public sealed record SampleRenamed(Guid Id);
public sealed record ScheduledSample(Guid Id);

public static class RenameSampleHandler
{
    public static async Task Handle(RenameSample command, SampleDbContext db, IAuditWriter audit,
        IMessageContext messages, CancellationToken cancellationToken)
    {
        var entity = await db.Entities.SingleAsync(item => item.Id == command.Id, cancellationToken);
        var before = JsonSerializer.Serialize(entity.Name);
        entity.Name = command.Name;
        audit.Append(db, new AuditChange("operator-1", "rename", nameof(SampleEntity), entity.Id.ToString(),
            before, JsonSerializer.Serialize(entity.Name), "192.0.2.1", command.Id.ToString()));

        await messages.PublishAsync(new SampleRenamed(entity.Id));
        await db.SaveChangesAsync(cancellationToken);
        if (command.RollBack)
            throw new InvalidOperationException("The sample change should roll back.");
    }
}

public static class SampleRenamedHandler
{
    public static async Task Handle(SampleRenamed message, SampleDbContext db, DeliveryProbe probe,
        CancellationToken cancellationToken)
    {
        var entity = await db.Entities.AsNoTracking().SingleAsync(item => item.Id == message.Id, cancellationToken);
        probe.Delivered.TryAdd(message.Id, entity.Name);
    }
}

public static class ScheduledSampleHandler
{
    public static void Handle(ScheduledSample message, DeliveryProbe probe, IUtcClock clock) =>
        probe.Scheduled.Enqueue((message.Id, clock.UtcNow));
}

public sealed class DeliveryProbe
{
    public System.Collections.Concurrent.ConcurrentDictionary<Guid, string> Delivered { get; } = new();
    public System.Collections.Concurrent.ConcurrentQueue<(Guid Id, DateTimeOffset At)> Scheduled { get; } = new();
}
