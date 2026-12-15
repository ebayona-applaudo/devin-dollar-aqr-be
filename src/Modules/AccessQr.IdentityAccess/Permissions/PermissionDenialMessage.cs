using System.Globalization;
using System.Resources;

namespace AccessQr.IdentityAccess.Permissions;

public static class PermissionDenialMessage
{
    private static readonly ResourceManager Messages =
        new("AccessQr.IdentityAccess.Permissions.PermissionMessages", typeof(PermissionDenialMessage).Assembly);

    /// <summary>The permission's label in <paramref name="culture"/>, or null when the catalog label applies.</summary>
    public static string? TranslatedLabel(string permission, CultureInfo culture) =>
        Messages.GetString(permission, culture);

    public static string Format(string label, CultureInfo culture) =>
        string.Format(culture, Messages.GetString("DENIED", culture)!, label);
}
