using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Ardalis.GuardClauses;

namespace AccessQr.SharedKernel.Audit;

public sealed record AuditChange(
    string Actor, string Action, string EntityType, string EntityId,
    string? BeforeJson, string? AfterJson, string? IpAddress, string CorrelationId)
{
    public const string SystemActor = "system";
    public DateTimeOffset? OccurredAtUtc { get; init; }
}

public interface IAuditWriter
{
    void Append(ModuleDbContext context, AuditChange change);
}

public sealed class AuditWriter(IUtcClock clock) : IAuditWriter
{
    public void Append(ModuleDbContext context, AuditChange change)
    {
        Guard.Against.NullOrWhiteSpace(change.Actor);
        Guard.Against.NullOrWhiteSpace(change.Action);
        Guard.Against.NullOrWhiteSpace(change.EntityType);
        Guard.Against.NullOrWhiteSpace(change.EntityId);
        Guard.Against.NullOrWhiteSpace(change.CorrelationId);
        context.Add(new AuditRecord(change, change.OccurredAtUtc?.ToUniversalTime() ?? clock.UtcNow));
    }
}
