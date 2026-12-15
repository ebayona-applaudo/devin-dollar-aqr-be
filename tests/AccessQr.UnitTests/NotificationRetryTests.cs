using AccessQr.Notifications;
using AccessQr.Notifications.Domain;
using MailKit.Net.Smtp;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class NotificationRetryTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("ana@@example", false)]
    [InlineData("", false)]
    [InlineData("ana@example", false)]
    [InlineData("ana@.example", false)]
    [InlineData("ana@example.test", true)]
    public void Only_plain_valid_addresses_are_eligible(string address, bool expected) =>
        Assert.Equal(expected, RecipientEligibility.IsValid(address));

    [Fact]
    public void Smtp_5xx_is_undeliverable_without_retry()
    {
        var rejected = SmtpNotificationSender.Rejection((SmtpStatusCode)550);
        var decision = DeliveryDecision.For(NotificationType.REQUEST_APPROVED, rejected.Result, true, 1,
            NotificationOptions.DefaultRetryDelays(), At);

        Assert.Equal(new DeliveryDecision(NotificationStatus.Undeliverable, null, false), decision);
    }

    [Theory]
    [InlineData(NotificationType.REQUEST_APPROVED, true)]
    [InlineData(NotificationType.DeliveryPermanentlyFailed, false)]
    [InlineData(NotificationType.EmailServiceDegraded, false)]
    public void Smtp_4xx_retries_from_each_failure_then_alerts_only_for_non_service_alerts(NotificationType type, bool alert)
    {
        var temporary = SmtpNotificationSender.Rejection((SmtpStatusCode)450);
        var delays = NotificationOptions.DefaultRetryDelays();
        var at = At;
        var expectedMinutes = new[] { 5, 15, 60, 1440 };
        for (var i = 0; i < expectedMinutes.Length; i++)
        {
            var decision = DeliveryDecision.For(type, temporary.Result, true, i + 1, delays, at);
            at = at.AddMinutes(expectedMinutes[i]);
            Assert.Equal(new DeliveryDecision(NotificationStatus.Pending, at, false), decision);
        }

        Assert.Equal(new DeliveryDecision(NotificationStatus.PermanentlyFailed, null, alert),
            DeliveryDecision.For(type, temporary.Result, true, 5, delays, at));
    }

    [Fact]
    public void Outage_raises_one_alert_only_after_sixty_minutes()
    {
        var outage = new EmailOutage(At);
        var threshold = new NotificationOptions().DegradationThreshold;
        Assert.False(outage.RaiseAlert(At.AddMinutes(60), threshold));
        Assert.Null(outage.AlertedAt);
        Assert.True(outage.RaiseAlert(At.AddMinutes(61), threshold));
        Assert.Equal(At.AddMinutes(61), outage.AlertedAt);
        Assert.False(outage.RaiseAlert(At.AddMinutes(62), threshold));
    }
}
