using AccessQr.SharedKernel.Domain;

namespace AccessQr.SharedKernel.Audit;

public sealed class AuditRecord : Entity
{
    private AuditRecord() { }

    internal AuditRecord(AuditChange change, DateTimeOffset occurredAtUtc)
    {
        Id = Guid.NewGuid();
        Actor = change.Actor;
        Action = change.Action;
        EntityType = change.EntityType;
        EntityId = change.EntityId;
        BeforeJson = change.BeforeJson;
        AfterJson = change.AfterJson;
        OccurredAtUtc = occurredAtUtc;
        IpAddress = change.IpAddress;
        CorrelationId = change.CorrelationId;
    }

    public string Actor { get; private set; } = null!;
    public string Action { get; private set; } = null!;
    public string EntityType { get; private set; } = null!;
    public string EntityId { get; private set; } = null!;
    public string? BeforeJson { get; private set; }
    public string? AfterJson { get; private set; }
    public DateTimeOffset OccurredAtUtc { get; private set; }
    public string? IpAddress { get; private set; }
    public string CorrelationId { get; private set; } = null!;
}
