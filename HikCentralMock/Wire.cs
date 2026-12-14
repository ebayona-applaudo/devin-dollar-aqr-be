using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HikCentralMock;

internal static class Wire
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict
    };
    public const string DateFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    public static IResult Success(object data) => Results.Json(new { code = "0", msg = "Success", data });
    public static IResult Error(string code, string msg) => Results.Json(new { code, msg, data = (object?)null });

    public static RequestError Required() => new("0x00072001", "Required parameter missing");
    public static RequestError OutOfRange() => new("0x00072002", "Parameter out of range");
    public static RequestError BadFormat() => new("0x00072003", "Invalid parameter format");
    public static RequestError NotFound() => new("0x00072202", "Resource does not exist");

    public static DateTimeOffset Time(string value) =>
        DateTimeOffset.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : throw BadFormat();

    public static string RequiredText(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw Required();

    public static int InRange(int? value, int min, int max) => value switch
    {
        null => throw Required(),
        _ when value < min || value > max => throw OutOfRange(),
        _ => value.Value
    };

    public static IResult Page<T>(IReadOnlyList<T> items, int pageNo, int pageSize) =>
        Success(new { total = items.Count, pageNo, pageSize, list = items.Skip((int)Math.Min(items.Count, (pageNo - 1L) * pageSize)).Take(pageSize) });
}

internal sealed class RequestError(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
