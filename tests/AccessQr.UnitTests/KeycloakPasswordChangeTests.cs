using AccessQr.Audit.Commands;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class KeycloakPasswordChangeTests
{
    [Theory]
    [InlineData("UPDATE_PASSWORD", null, true)]
    [InlineData("UPDATE_PASSWORD_ERROR", "password_rejected", false)]
    public void Maps_saved_password_updates(string type, string? error, bool succeeded)
    {
        var change = Assert.IsType<KeycloakPasswordChange>(KeycloakPasswordChange.Map(
            new("event-id", 42, type, "accessqr-webapp", "subject", "127.0.0.1", error, null), "accessqr-webapp"));
        Assert.Equal("keycloak-password:event-id", change.CorrelationId);
        Assert.Equal("subject", change.Subject);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(42), change.OccurredAtUtc);
        Assert.Equal("127.0.0.1", change.IpAddress);
        Assert.Equal(succeeded, change.Succeeded);
        Assert.Equal(error, change.Error);
    }

    [Theory]
    [InlineData("UPDATE_PASSWORD", "accessqr-webapp", null, "subject")]
    [InlineData("UPDATE_PASSWORD_ERROR", "accessqr-webapp", "event-id", " ")]
    [InlineData("UPDATE_PASSWORD", "accessqr-backoffice", "event-id", "subject")]
    [InlineData("UPDATE_CREDENTIAL", "accessqr-webapp", "event-id", "subject")]
    public void Ignores_unidentifiable_and_unrelated_events(string type, string client, string? id, string? subject) =>
        Assert.Null(KeycloakPasswordChange.Map(new(id, 42, type, client, subject, null, null, null), "accessqr-webapp"));
}
