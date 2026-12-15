using System.Globalization;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Seed;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class PermissionDenialMessageTests
{
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public static TheoryData<string, string> SeededPermissions()
    {
        var seed = IdentitySeed.Load(Path.Combine(AppContext.BaseDirectory, "seed/accessqr-seed.json"));
        var data = new TheoryData<string, string>();
        foreach (var module in seed.PermissionModules!)
        foreach (var action in module.Actions)
            data.Add($"{module.Code}:{action.Action}", action.Label);
        return data;
    }

    [Theory]
    [MemberData(nameof(SeededPermissions))]
    public void Every_seeded_permission_is_denied_in_Spanish_from_the_catalog_and_in_English_from_resources(
        string permission, string catalogLabel)
    {
        Assert.Null(PermissionDenialMessage.TranslatedLabel(permission, Spanish));
        Assert.Equal($"No tiene permisos para {catalogLabel}", PermissionDenialMessage.Format(catalogLabel, Spanish));

        var english = PermissionDenialMessage.TranslatedLabel(permission, English);
        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.Equal($"You do not have permission to {english}", PermissionDenialMessage.Format(english, English));
    }

    [Fact]
    public void A_permission_without_an_English_label_keeps_the_catalog_label()
    {
        Assert.Null(PermissionDenialMessage.TranslatedLabel("NEW_MODULE:READ", English));
    }
}
