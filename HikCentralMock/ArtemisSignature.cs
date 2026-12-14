using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace HikCentralMock;

public static class ArtemisSignature
{
    private static readonly HashSet<string> ExcludedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "x-ca-signature", "x-ca-signature-headers", "accept", "content-md5", "content-type", "date",
        "content-length", "server", "connection", "host", "transfer-encoding", "x-application-context",
        "content-encoding", "userid"
    };

    internal static IResult? Validate(HttpRequest request, string appKey, string appSecret)
    {
        var headers = request.Headers;
        var key = headers["X-Ca-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key))
            return Wire.Error("0x02401000", "No AppKey");
        if (!string.Equals(key, appKey, StringComparison.Ordinal))
            return Wire.Error("0x02401001", "Partner of the AppKey does not exist");

        var signature = headers["X-Ca-Signature"].ToString();
        if (string.IsNullOrWhiteSpace(signature))
            return Wire.Error("0x02401002", "No signature");

        if (!long.TryParse(headers["X-Ca-Timestamp"], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !Guid.TryParseExact(headers["X-Ca-Nonce"], "D", out _)
            || !headers.ContainsKey("Accept") || !headers.ContainsKey("Content-Type")
            || !TryBuildStringToSign(request, out var canonical))
            return Wire.Error("0x02401003", "Invalid signature");

        var expected = Sign(canonical, appSecret);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), Encoding.UTF8.GetBytes(expected))
            ? null
            : Wire.Error("0x02401003", "Invalid signature");
    }

    public static string Sign(string canonical, string appSecret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(canonical)));

    public static bool TryBuildStringToSign(HttpRequest request, out string canonical)
    {
        canonical = string.Empty;
        var headers = request.Headers;
        var names = headers["X-Ca-Signature-Headers"].ToString().Split(',');
        var lines = new List<string> { request.Method.ToUpperInvariant(), headers.Accept.ToString() };
        if (headers.TryGetValue("Content-MD5", out var md5))
            lines.Add(md5.ToString());
        lines.Add(headers.ContentType.ToString());
        if (headers.TryGetValue("Date", out var date))
            lines.Add(date.ToString());

        string? previous = null;
        foreach (var name in names)
        {
            if (name.Length == 0 || name != name.ToLowerInvariant() || ExcludedHeaders.Contains(name)
                || (previous is not null && StringComparer.Ordinal.Compare(previous, name) >= 0)
                || !headers.TryGetValue(name, out var value))
                return false;
            lines.Add($"{name}:{value.ToString().Trim()}");
            previous = name;
        }

        var target = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(target) || !target.StartsWith('/'))
            target = request.PathBase.ToUriComponent() + request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        var queryStart = target.IndexOf('?');
        if (queryStart >= 0 && queryStart < target.Length - 1)
        {
            var parameters = target[(queryStart + 1)..].Split('&');
            target = target[..(queryStart + 1)] + string.Join('&', parameters.OrderBy(
                part => Uri.UnescapeDataString(part.Split('=', 2)[0].Replace('+', ' ')), StringComparer.Ordinal));
        }

        lines.Add(target);
        canonical = string.Join('\n', lines);
        return true;
    }
}
