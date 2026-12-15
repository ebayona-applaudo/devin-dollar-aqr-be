using System.Net;
using System.Net.Sockets;
using AccessQr.Notifications;
using AccessQr.Notifications.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class NotificationRetryTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Configured_retry_delays_replace_the_default_schedule(bool configureDelays)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        if (configureDelays)
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:RetryDelays:0"] = "00:00:03",
                ["Email:RetryDelays:1"] = "00:00:07"
            });
        }

        var configuration = builder.Build();
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddNotifications(configuration)
            .BuildServiceProvider();
        var delays = services.GetRequiredService<IOptions<NotificationOptions>>().Value.RetryDelays;

        Assert.Equal(configureDelays
            ? [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7)]
            : NotificationOptions.DefaultRetryDelays(), delays);
    }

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

    [Fact]
    public async Task Waiting_for_a_busy_smtp_slot_times_out_without_opening_another_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new TestSmtpOptions { Value = Settings(timeoutSeconds: 30) };
        using var sender = new SmtpNotificationSender(options, Options.Create(new NotificationOptions { MaxConcurrency = 1 }));

        var first = SendAsync(cancellation.Token);
        try
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellation.Token);
            options.Value = Settings(timeoutSeconds: 1);

            var second = await SendAsync(CancellationToken.None).WaitAsync(cancellation.Token);

            Assert.Equal(new NotificationSendOutcome(NotificationSendResult.TransientFailure, "SMTP_TIMEOUT"), second);
            Assert.False(first.IsCompleted);
            Assert.False(listener.Pending());
        }
        finally
        {
            await cancellation.CancelAsync();
            await first;
        }

        Task<NotificationSendOutcome> SendAsync(CancellationToken token) =>
            sender.SendAsync("recipient@example.test", "Asunto", "<p>Correo</p>", null, token);

        SmtpOptions Settings(int timeoutSeconds) => new()
        {
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            SenderAddress = "sender@example.test",
            Security = SecureSocketOptions.None,
            TimeoutSeconds = timeoutSeconds
        };
    }

    private sealed class TestSmtpOptions : IOptions<SmtpOptions>
    {
        public required SmtpOptions Value { get; set; }
    }

    [Theory]
    [InlineData(NotificationType.REQUEST_APPROVED, true)]
    [InlineData(NotificationType.DeliveryPermanentlyFailed, false)]
    [InlineData(NotificationType.EmailServiceDegraded, false)]
    [InlineData(NotificationType.DIRECTORY_RUN_ABORTED, false)]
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
