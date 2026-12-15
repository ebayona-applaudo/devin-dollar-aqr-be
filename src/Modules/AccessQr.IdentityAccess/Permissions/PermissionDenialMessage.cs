using System.Globalization;
using System.Resources;

namespace AccessQr.IdentityAccess.Permissions;

public static class PermissionDenialMessage
{
    public const string LoginHistory = "LOGIN_HISTORY_DENIED";

    private static readonly ResourceManager Messages =
        new("AccessQr.IdentityAccess.Permissions.PermissionMessages", typeof(PermissionDenialMessage).Assembly);

    /// <summary>The permission's label in <paramref name="culture"/>, or null when the catalog label applies.</summary>
    public static string? TranslatedLabel(string permission, CultureInfo culture) =>
        Messages.GetString(permission, culture);

    /// <summary>The endpoint-specific message stored under <paramref name="key"/>, or the key itself as literal text.</summary>
    public static string Custom(string key, CultureInfo culture) => Messages.GetString(key, culture) ?? key;

    public static string Format(string label, CultureInfo culture) =>
        string.Format(culture, Messages.GetString("DENIED", culture)!, label);
}
