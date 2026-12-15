using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;

namespace AccessQr.Notifications;

public sealed class SmtpNotificationSender(IOptions<SmtpOptions> configured, IOptions<NotificationOptions> email)
    : INotificationTransport, IDisposable
{
    private readonly SemaphoreSlim _connections = new(email.Value.MaxConcurrency, email.Value.MaxConcurrency);

    public async Task<NotificationSendOutcome> SendAsync(string recipient, string subject, string html, InlineQrImage? qr,
        CancellationToken cancellationToken)
    {
        var options = configured.Value;
        if (string.IsNullOrWhiteSpace(options.Host) || options.Port is <= 0 or > 65535
            || !MailboxAddress.TryParse(options.SenderAddress, out var sender) || options.TimeoutSeconds <= 0)
            return new(NotificationSendResult.TransientFailure, "SMTP_NOT_CONFIGURED");
        if (!MailboxAddress.TryParse(recipient, out var address))
            return new(NotificationSendResult.PermanentFailure, "INVALID_RECIPIENT");

        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress(options.SenderName, sender.Address));
        message.To.Add(address);
        message.Subject = subject.Replace('\r', ' ').Replace('\n', ' ');
        var body = new BodyBuilder { HtmlBody = html };
        if (qr is not null)
        {
            var inline = body.LinkedResources.Add(qr.FileName, qr.Png.ToArray(), ContentType.Parse("image/png"));
            inline.ContentId = qr.ContentId;
            body.Attachments.Add(qr.FileName, qr.Png.ToArray(), ContentType.Parse("image/png"));
        }

        message.Body = body.ToMessageBody();
        await _connections.WaitAsync(cancellationToken);
        try
        {
            return await SendMessageAsync(options, message, cancellationToken);
        }
        finally
        {
            _connections.Release();
        }
    }

    private static async Task<NotificationSendOutcome> SendMessageAsync(SmtpOptions options, MimeMessage message,
        CancellationToken cancellationToken)
    {
        using var client = new SmtpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            await client.ConnectAsync(options.Host, options.Port, options.Security, timeout.Token);
            if (!string.IsNullOrEmpty(options.Username))
                await client.AuthenticateAsync(options.Username, options.Password, timeout.Token);
            await client.SendAsync(message, timeout.Token);
            return new(NotificationSendResult.Sent);
        }
        catch (OperationCanceledException)
        {
            return new(NotificationSendResult.TransientFailure,
                cancellationToken.IsCancellationRequested ? "SMTP_INTERRUPTED" : "SMTP_TIMEOUT");
        }
        catch (SmtpCommandException exception)
        {
            return Rejection(exception.StatusCode);
        }
        catch (NotSupportedException)
        {
            return new(NotificationSendResult.TransientFailure, "SMTP_CAPABILITY_UNSUPPORTED");
        }
        catch (Exception exception) when (exception is MailKit.Security.AuthenticationException
            or MailKit.Security.SaslException or System.Security.Authentication.AuthenticationException)
        {
            return new(NotificationSendResult.TransientFailure, "SMTP_AUTHENTICATION_FAILED");
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException
            or SmtpProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException
            or MailKit.Security.SslHandshakeException or TimeoutException)
        {
            return new(NotificationSendResult.TransientFailure, "SMTP_UNAVAILABLE");
        }
    }

    internal static NotificationSendOutcome Rejection(SmtpStatusCode code) => new((int)code >= 500
        ? NotificationSendResult.PermanentFailure : NotificationSendResult.TransientFailure, "SMTP_REJECTED");

    public void Dispose() => _connections.Dispose();
}
