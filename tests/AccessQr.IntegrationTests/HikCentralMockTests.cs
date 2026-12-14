using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class HikCentralMockTests(BackendFixtures fixtures)
{
    private const string Add = "/artemis/api/visitor/v2/appointment";
    private const string Delete = "/artemis/api/visitor/v1/appointment/single/delete";
    private const string List = "/artemis/api/visitor/v1/appointment/appointmentlist";
    private const string Status = "/artemis/api/visitor/v1/appointment/getVisitorStatus";
    private const string Qr = "/artemis/api/visitor/v1/visitor/qr/get";
    private const string Levels = "/artemis/api/acs/v1/privilege/group";
    private const string Version = "/artemis/api/common/v1/version";
    private const string Start = "2021-05-09T15:00:00+08:00";
    private const string End = "2021-05-14T15:00:00+08:00";

    [Theory]
    [InlineData("1479968678000", null)]
    [InlineData(null, null)]
    [InlineData("2021-05-09T07:00:00Z", "client-nonce")]
    public async Task Accepts_signatures_without_requiring_timestamp_or_nonce_formats(string? timestamp, string? nonce)
    {
        using var client = await fixtures.CreateMockClientAsync();
        const string contentType = "text/plain;charset=UTF-8";
        using var request = new HttpRequestMessage(HttpMethod.Post, Version) { Content = new ByteArrayContent([]) };
        request.Headers.Add("Accept", "*/*");
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        var signedHeaders = new List<(string Name, string Value)>
        {
            ("header-a", "A"),
            ("header-b", "b"),
            ("x-ca-key", BackendFixtures.MockAppKey)
        };
        if (nonce is not null)
            signedHeaders.Add(("x-ca-nonce", nonce));
        if (timestamp is not null)
            signedHeaders.Add(("x-ca-timestamp", timestamp));
        foreach (var (name, value) in signedHeaders)
            request.Headers.Add(name, value);

        request.Headers.Add("X-Ca-Signature-Headers", string.Join(',', signedHeaders.Select(header => header.Name)));
        var headerLines = string.Join('\n', signedHeaders.Select(header => $"{header.Name}:{header.Value}"));
        var canonical = $"POST\n*/*\n{contentType}\n{headerLines}\n{Version}";
        request.Headers.Add("X-Ca-Signature", Convert.ToBase64String(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(BackendFixtures.MockAppSecret), Encoding.UTF8.GetBytes(canonical))));

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("V3.0.1", Text(Success(await response.Content.ReadFromJsonAsync<JsonElement>()), "softVersion"));
    }

    [Fact]
    public async Task Reservations_round_trip_over_trusted_https_and_delete()
    {
        using var client = await fixtures.CreateMockClientAsync();
        await Reset(client);

        var added = Success(await Send(client, Add, Reservation()));
        var id = Text(added, "appointRecordId");
        var visitorId = Text(added, "visitorId");
        var code = Text(added, "appointCode");
        var image = Text(added, "qrCodeImage");
        Assert.NotEmpty(id);
        Assert.NotEmpty(visitorId);
        Assert.Matches("^[0-9]{4}$", code);
        AssertPng(image);

        var first = Assert.Single(Success(await Send(client, List, Window())).GetProperty("list").EnumerateArray());
        Assert.Equal(id, Text(first, "appointID"));
        Assert.Equal(code, Text(first, "appointCode"));
        Assert.Equal(0, first.GetProperty("appointStatus").GetInt32());
        Assert.Equal(Start, Text(first, "appointStartTime"));
        Assert.Equal(End, Text(first, "appointEndTime"));
        Assert.Equal("SOL-2026-001 visitor 1", Text(first.GetProperty("visitorInfo"), "remark"));
        Assert.Equal(3, first.GetProperty("accessInfo").GetProperty("qrCodeValidNum").GetInt32());
        var pluma = Assert.Single(first.GetProperty("accessInfo").GetProperty("accessLevelList").EnumerateArray());
        Assert.Equal("Pluma", Text(pluma.GetProperty("accessLevel").GetProperty("baseInfo"), "name"));

        var qr = Success(await Send(client, Qr, new { visitorId }));
        Assert.Equal(image, Text(qr.GetProperty("qRCodeInfo"), "qrCodeImage"));
        Assert.Equal("0", Text(Success(await Send(client, Status, new { visitorId, visitTimePoint = Start })), "visitorStatus"));

        var unlimited = Success(await Send(client, Add, Reservation(uses: 0, levelId: 2), userId: "optional"));
        var duplicate = Success(await Send(client, Add, Reservation()));
        Assert.NotEqual(id, Text(duplicate, "appointRecordId"));
        var molinete = Assert.Single(Success(await Send(client, List, Window())).GetProperty("list").EnumerateArray(),
            item => Text(item, "appointID") == Text(unlimited, "appointRecordId"));
        Assert.Equal(0, molinete.GetProperty("accessInfo").GetProperty("qrCodeValidNum").GetInt32());
        var molineteLevel = Assert.Single(molinete.GetProperty("accessInfo").GetProperty("accessLevelList").EnumerateArray());
        Assert.Equal(2, molineteLevel.GetProperty("accessLevel").GetProperty("id").GetInt32());
        Assert.Equal(0, Success(await Send(client, List, Window(state: 2))).GetProperty("total").GetInt32());
        Assert.Equal(0, Success(await Send(client, List, Window(visitorName: "nobody"))).GetProperty("total").GetInt32());
        Assert.Contains(Success(await Send(client, List, Window(appointCode: code, visitorName: "ana"))).GetProperty("list").EnumerateArray(),
            item => Text(item, "appointID") == id);

        Assert.Equal("", Success(await Send(client, Delete, new { appointRecordId = id })).GetString());
        Assert.Equal("0x00072202", Text(await Send(client, Delete, new { appointRecordId = id }), "code"));
        Assert.Equal("0x00072202", Text(await Send(client, Qr, new { visitorId }), "code"));
        Assert.Equal("0x00072202", Text(await Send(client, Status, new { visitorId, visitTimePoint = Start }), "code"));
        Assert.DoesNotContain(Success(await Send(client, List, Window())).GetProperty("list").EnumerateArray(),
            item => Text(item, "appointID") == id);
    }

    [Fact]
    public async Task Rejects_bad_signatures_and_invalid_reservations_without_writing()
    {
        using var client = await fixtures.CreateMockClientAsync();
        await Reset(client);

        Assert.Equal("0x02401000", Text(await Send(client, Add, Reservation(), key: ""), "code"));
        Assert.Equal("0x02401001", Text(await Send(client, Add, Reservation(), key: "unknown"), "code"));
        Assert.Equal("0x02401002", Text(await Send(client, Add, Reservation(), omitSignature: true), "code"));
        Assert.Equal("0x02401003", Text(await Send(client, Add, Reservation(), secret: "wrong"), "code"));
        Assert.Equal("0x00072001", Text(await Send(client, Add, new { appointStartTime = Start }), "code"));
        Assert.Equal("0x00072002", Text(await Send(client, Add, Reservation(end: "2021-05-08T15:00:00+08:00")), "code"));
        Assert.Equal("0x00072002", Text(await Send(client, Add, Reservation(uses: 101)), "code"));
        Assert.Equal("0x00072002", Text(await Send(client, List, Window(state: 3)), "code"));
        Assert.Equal("0x00072003", Text(await Send(client, Add, Reservation(givenName: "A:na")), "code"));
        Assert.Equal("0x00072003", Text(await Send(client, Add, Reservation(end: "2021-05-14T15:00:00Z")), "code"));
        Assert.Equal("0x00072202", Text(await Send(client, Add, Reservation(levelId: 999)), "code"));
        Assert.Equal("0x00072202", Text(await Send(client, Add, Reservation(levelId: 6)), "code"));
        Assert.Empty(Success(await Send(client, List, Window())).GetProperty("list").EnumerateArray());
    }

    [Fact]
    public async Task Seeds_levels_pages_by_type_and_clears_state_on_reset_and_restart()
    {
        using var client = await fixtures.CreateMockClientAsync();
        await Reset(client);
        var expected = new[] { "Pluma", "Molinete", "Visitantes_SalaReuniones", "Visitantes_Showroom", "Visitantes_SalaConferencias" };
        for (var index = 0; index < expected.Length; index++)
        {
            var page = Success(await Send(client, Levels, new { pageNo = index + 1, pageSize = 1, type = 2 }));
            Assert.Equal(expected.Length, page.GetProperty("total").GetInt32());
            Assert.Equal(index + 1, page.GetProperty("pageNo").GetInt32());
            Assert.Equal(1, page.GetProperty("pageSize").GetInt32());
            var level = Assert.Single(page.GetProperty("list").EnumerateArray());
            Assert.Equal(expected[index], Text(level, "privilegeGroupName"));
            Assert.Equal((index + 1).ToString(CultureInfo.InvariantCulture), Text(level, "privilegeGroupId"));
            Assert.Equal(6, level.GetProperty("ElementList")[0].GetProperty("BaseInfo").GetProperty("ElementType").GetInt32());
            if (index == 4)
                Assert.Equal("", Text(level.GetProperty("timeSchedule"), "name"));
        }
        var accessControl = Success(await Send(client, Levels, new { pageNo = 1, pageSize = 10, type = 1 }));
        Assert.Equal("6", Text(Assert.Single(accessControl.GetProperty("list").EnumerateArray()), "privilegeGroupId"));

        var levelRequest = new { pageNo = 1, pageSize = 10, type = 2 };
        var defaultSeed = Success(await Send(client, Levels, levelRequest));
        Success(await Send(client, Add, Reservation()));
        await Reset(client, "empty");
        var empty = Success(await Send(client, Levels, levelRequest));
        Assert.Equal(0, empty.GetProperty("total").GetInt32());
        Assert.Empty(empty.GetProperty("list").EnumerateArray());
        Assert.Empty(Success(await Send(client, List, Window())).GetProperty("list").EnumerateArray());
        await Reset(client);
        Assert.Equal(defaultSeed.GetRawText(), Success(await Send(client, Levels, levelRequest)).GetRawText());
        Success(await Send(client, Add, Reservation()));

        await fixtures.RestartMockAsync();
        using var restarted = await fixtures.CreateMockClientAsync();
        Assert.Empty(Success(await Send(restarted, List, Window())).GetProperty("list").EnumerateArray());
        Assert.Equal(defaultSeed.GetRawText(), Success(await Send(restarted, Levels, levelRequest)).GetRawText());
        var version = Success(await Send(restarted, Version, null));
        Assert.Equal("VMSPlatform", Text(version, "produceName"));
        Assert.Equal("V3.0.1", Text(version, "softVersion"));
    }

    private static object Reservation(int uses = 3, int levelId = 1, string givenName = "Ana", string end = End) => new
    {
        appointStartTime = Start,
        appointEndTime = end,
        visitReasonType = 2,
        visitorInfoList = new[]
        {
            new
            {
                VisitorInfo = new
                {
                    visitorFamilyName = "Pérez",
                    visitorGivenName = givenName,
                    gender = 0,
                    remark = "SOL-2026-001 visitor 1"
                }
            }
        },
        accessInfo = new { qrCodeValidNum = uses, accessLevelList = new[] { new { accessLevel = new { id = levelId } } } }
    };

    private static object Window(int state = -1, string appointCode = "", string visitorName = "") => new
    {
        pageNo = 1,
        pageSize = 100,
        appointStartTime = Start,
        appointEndTime = End,
        appointState = state,
        appointCode,
        visitorName
    };

    private static async Task Reset(HttpClient client, string? seed = null)
    {
        using var reply = await client.PostAsync("/mock/reset", seed is null ? null : JsonContent.Create(new { seed }));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Success(await reply.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static async Task<JsonElement> Send(HttpClient client, string path, object? body,
        string secret = BackendFixtures.MockAppSecret, string key = BackendFixtures.MockAppKey,
        string? userId = null, bool omitSignature = false)
    {
        const string contentType = "application/json;charset=UTF-8";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body))
        };
        request.Headers.Add("Accept", "application/json");
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        if (key.Length != 0)
            request.Headers.Add("X-Ca-Key", key);
        request.Headers.Add("X-Ca-Nonce", nonce);
        request.Headers.Add("X-Ca-Timestamp", timestamp);
        request.Headers.Add("X-Ca-Signature-Headers", "x-ca-key,x-ca-nonce,x-ca-timestamp");
        if (!omitSignature)
        {
            var canonical = $"POST\napplication/json\n{contentType}\nx-ca-key:{key}\nx-ca-nonce:{nonce}\nx-ca-timestamp:{timestamp}\n{path}";
            request.Headers.Add("X-Ca-Signature", Convert.ToBase64String(
                HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(canonical))));
        }
        if (userId is not null)
            request.Headers.Add("userId", userId);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void AssertPng(string image)
    {
        var bytes = Convert.FromBase64String(image);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        Assert.Equal("IHDR", Encoding.ASCII.GetString(bytes, 12, 4));
        Assert.Equal(210, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)));
        Assert.Equal(210, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
        var dataLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(33, 4));
        Assert.Equal("IDAT", Encoding.ASCII.GetString(bytes, 37, 4));
        using var idat = new MemoryStream(bytes, 41, dataLength);
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var pixels = new MemoryStream();
        zlib.CopyTo(pixels);
        Assert.Equal(210 * 211, pixels.Length);
    }

    private static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;
    private static JsonElement Success(JsonElement envelope)
    {
        Assert.Equal("0", Text(envelope, "code"));
        Assert.Equal("Success", Text(envelope, "msg"));
        return envelope.GetProperty("data");
    }
}
