using Ardalis.GuardClauses;

namespace AccessQr.Audit.Domain;

public sealed class KeycloakEventCursor
{
    private KeycloakEventCursor() { }

    public KeycloakEventCursor(string clientId, long lastEventTimeMs, DateTimeOffset updatedAtUtc)
    {
        Guard.Against.NullOrWhiteSpace(clientId);
        ClientId = clientId.Trim();
        LastEventTimeMs = lastEventTimeMs;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
    }

    public string ClientId { get; private set; } = string.Empty;
    public long LastEventTimeMs { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Advance(long lastEventTimeMs, DateTimeOffset updatedAtUtc)
    {
        if (lastEventTimeMs > LastEventTimeMs)
            LastEventTimeMs = lastEventTimeMs;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
    }
}
