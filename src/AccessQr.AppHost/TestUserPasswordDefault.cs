using System.Security.Cryptography;
using Aspire.Hosting.Publishing;

namespace AccessQr.AppHost;

/// <summary>Generates test-user passwords that satisfy the password policy of the accessqr realm.</summary>
internal sealed class TestUserPasswordDefault : ParameterDefault
{
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Digits = "23456789";
    private const string Special = "!+?.$%&/()=@,";

    public override string GetDefaultValue()
    {
        char[] password =
        [
            .. RandomNumberGenerator.GetItems<char>(Upper, 2),
            .. RandomNumberGenerator.GetItems<char>(Digits, 2),
            .. RandomNumberGenerator.GetItems<char>(Special, 2),
            .. RandomNumberGenerator.GetItems<char>(Lower + Upper + Digits, 14)
        ];
        RandomNumberGenerator.Shuffle(password.AsSpan());
        return new string(password);
    }

    public override void WriteToManifest(ManifestPublishingContext context) =>
        new GenerateParameterDefault { MinLength = 20 }.WriteToManifest(context);
}
