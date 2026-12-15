using AccessQr.SharedKernel.Domain;

namespace AccessQr.Notifications.Domain;

internal sealed class EmailOutage : Entity
{
    private EmailOutage() { }

    internal EmailOutage(DateTimeOffset startedAt) => StartedAt = startedAt;

    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? AlertedAt { get; private set; }

    internal bool RaiseAlert(DateTimeOffset at, TimeSpan threshold)
    {
        if (AlertedAt is not null || at - StartedAt <= threshold)
            return false;

        AlertedAt = at;
        return true;
    }
}
