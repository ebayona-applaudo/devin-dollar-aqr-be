using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;

namespace AccessQr.Notifications;

public sealed class SmtpNotificationSender(IOptions<SmtpOptions> configured)
{
    public async Task<string?> SendAsync(string recipient, string subject, string html, InlineQrImage? qr,
        CancellationToken cancellationToken)
    {
        var options = configured.Value;
        if (string.IsNullOrWhiteSpace(options.Host) || options.Port is <= 0 or > 65535
            || !MailboxAddress.TryParse(options.SenderAddress, out var sender) || options.TimeoutSeconds <= 0)
            return "SMTP_NOT_CONFIGURED";
        if (!MailboxAddress.TryParse(recipient, out var address))
            return "INVALID_RECIPIENT";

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
        using var client = new SmtpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            await client.ConnectAsync(options.Host, options.Port, options.Security, timeout.Token);
            if (!string.IsNullOrEmpty(options.Username))
                await client.AuthenticateAsync(options.Username, options.Password, timeout.Token);
            await client.SendAsync(message, timeout.Token);
            return null;
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested ? "SMTP_INTERRUPTED" : "SMTP_TIMEOUT";
        }
        catch (SmtpCommandException)
        {
            return "SMTP_REJECTED";
        }
        catch (NotSupportedException)
        {
            return "SMTP_CAPABILITY_UNSUPPORTED";
        }
        catch (Exception exception) when (exception is MailKit.Security.AuthenticationException
            or MailKit.Security.SaslException or System.Security.Authentication.AuthenticationException)
        {
            return "SMTP_AUTHENTICATION_FAILED";
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException
            or SmtpProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException
            or MailKit.Security.SslHandshakeException)
        {
            return "SMTP_UNAVAILABLE";
        }
    }
}
