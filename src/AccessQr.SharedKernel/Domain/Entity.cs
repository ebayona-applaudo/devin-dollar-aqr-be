namespace AccessQr.SharedKernel.Domain;

public readonly record struct EntityId(Guid Value);

public abstract class Entity
{
    public Guid Id { get; private set; } = GuidV7.NewId();
}
