using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AccessQr.Api.HikCentral;

internal static class ArtemisRequestSigner
{
    private const string SignedHeaders = "X-Ca-Signature-Headers";

    public static string Sign(HttpRequestMessage request, Uri artemisUri, string appKey, string appSecret, DateTimeOffset now)
    {
        request.Headers.Add("X-Ca-Key", appKey);
        request.Headers.Add("X-Ca-Nonce", Guid.CreateVersion7(now).ToString());
        request.Headers.Add("X-Ca-Timestamp", now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(SignedHeaders, "x-ca-key,x-ca-nonce,x-ca-timestamp");

        var signature = ComputeSignature(BuildStringToSign(request, artemisUri), appSecret);
        request.Headers.Add("X-Ca-Signature", signature);
        return signature;
    }

    internal static string ComputeSignature(string canonical, string appSecret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(canonical)));

    internal static string BuildStringToSign(HttpRequestMessage request, Uri artemisUri)
    {
        var headers = request.Headers.NonValidated;
        var contentHeaders = request.Content!.Headers.NonValidated;
        var lines = new List<string> { request.Method.Method.ToUpperInvariant(), headers["Accept"].ToString() };
        if (contentHeaders.TryGetValues("Content-MD5", out var md5))
            lines.Add(md5.ToString());
        lines.Add(contentHeaders["Content-Type"].ToString());
        if (headers.TryGetValues("Date", out var date))
            lines.Add(date.ToString());

        foreach (var name in headers[SignedHeaders].ToString().ToLowerInvariant().Split(',').Order(StringComparer.Ordinal))
            lines.Add($"{name}:{headers[name].ToString().Trim()}");

        var target = artemisUri.AbsolutePath;
        if (artemisUri.Query.Length > 1)
        {
            var parameters = artemisUri.Query[1..].Split('&').OrderBy(
                part => Uri.UnescapeDataString(part.Split('=', 2)[0].Replace('+', ' ')), StringComparer.Ordinal);
            target += "?" + string.Join('&', parameters);
        }
        lines.Add(target);
        return string.Join('\n', lines);
    }
}
