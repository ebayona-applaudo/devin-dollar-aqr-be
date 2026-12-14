using HikCentralMock;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class HikCentralSignatureTests
{
    [Fact]
    public void Signs_known_message_with_hmac_sha256()
    {
        Assert.Equal("MFv1yLziXBdfBTiK2hGWcZ2CD2YhOtY1NX10uB1pFmM=",
            ArtemisSignature.Sign("known message", "known secret"));
    }

    [Fact]
    public void Canonicalizes_the_guide_example_without_optional_headers_or_trailing_line_feed()
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Path = "/artemis/api/example";
        request.QueryString = new QueryString("?qb=B&qa=a&x-body=x&a-body=a");
        request.Headers.Accept = "*/*";
        request.Headers.ContentType = "text/plain;charset=UTF-8";
        request.Headers["header-A"] = " A ";
        request.Headers["header-B"] = "b";
        request.Headers["X-Ca-Key"] = "29666671";
        request.Headers["X-Ca-Timestamp"] = "1479968678000";
        request.Headers["X-Ca-Signature-Headers"] = "header-a,header-b,x-ca-key,x-ca-timestamp";
        request.Headers["userId"] = "unsigned";

        Assert.True(ArtemisSignature.TryBuildStringToSign(request, out var canonical));
        Assert.Equal("""
            POST
            */*
            text/plain;charset=UTF-8
            header-a:A
            header-b:b
            x-ca-key:29666671
            x-ca-timestamp:1479968678000
            /artemis/api/example?a-body=a&qa=a&qb=B&x-body=x
            """, canonical);
    }
}
