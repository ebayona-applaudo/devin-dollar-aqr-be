namespace AccessQr.SharedKernel.Time;

public interface IUtcClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class UtcClock(TimeProvider timeProvider) : IUtcClock
{
    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
}
