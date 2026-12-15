using AccessQr.CorporateDirectory;
using MimeKit;

namespace AccessQr.Notifications;

public sealed class RecipientEligibility(ICorporateDirectory directory)
{
    internal static bool IsValid(string address)
    {
        var at = address.IndexOf('@');
        if (address.Length > 254 || at <= 0 || at >= address.Length - 2 || at != address.LastIndexOf('@'))
            return false;

        var domain = address[(at + 1)..];
        return domain.Contains('.') && domain.Split('.').All(label => label.Length > 0)
            && !address.Any(char.IsWhiteSpace)
            && MailboxAddress.TryParse(address, out var mailbox) && mailbox.Address == address
            && string.IsNullOrEmpty(mailbox.Name);
    }

    internal async Task<RecipientCheck> CheckAsync(string? recipient, CancellationToken cancellationToken)
    {
        var address = recipient?.Trim();
        if (address is null || !IsValid(address))
            return RecipientCheck.Invalid;
        if (!address.EndsWith("@dollarcity.com", StringComparison.OrdinalIgnoreCase)
            && !address.EndsWith("@camco.com.sv", StringComparison.OrdinalIgnoreCase))
            return RecipientCheck.Eligible;

        return await directory.FindByEmailAsync(address, cancellationToken) switch
        {
            DirectoryLookupResult.Found { User.AccountEnabled: true } => RecipientCheck.Eligible,
            DirectoryLookupResult.Found => RecipientCheck.Disabled,
            DirectoryLookupResult.NotFound => RecipientCheck.NotFound,
            DirectoryLookupResult.Unavailable { Reason: DirectoryUnavailableReason.Timeout } => RecipientCheck.DirectoryTimeout,
            DirectoryLookupResult.Unavailable => RecipientCheck.DirectoryUnavailable,
            _ => throw new InvalidOperationException("Unrecognized directory result.")
        };
    }
}

internal enum RecipientCheck
{
    Eligible, Invalid, Disabled, NotFound, DirectoryTimeout, DirectoryUnavailable
}
