using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using QRCoder;

namespace HikCentralMock;

internal static class QrImage
{
    private const int Size = 210;

    public static string Create(string visitorId)
    {
        using var qr = QRCodeGenerator.GenerateQrCode($"hikcentral-mock:{visitorId}", QRCodeGenerator.ECCLevel.M);
        var modules = qr.ModuleMatrix;
        var scale = Size / modules.Count;
        var offset = (Size - modules.Count * scale) / 2;
        var scanlines = new byte[Size * (Size + 1)];
        for (var y = 0; y < Size; y++)
        {
            var row = scanlines.AsSpan(y * (Size + 1) + 1, Size);
            row.Fill(255);
            if (y < offset || y >= offset + modules.Count * scale)
                continue;

            var moduleRow = modules[(y - offset) / scale];
            for (var x = 0; x < modules.Count; x++)
                if (moduleRow[x])
                    row.Slice(offset + x * scale, scale).Clear();
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header[..4], Size);
        BinaryPrimitives.WriteInt32BigEndian(header[4..8], Size);
        header[8] = 8;
        WriteChunk(png, "IHDR"u8, header);
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(scanlines);
        WriteChunk(png, "IDAT"u8, pixels.ToArray());
        WriteChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return Convert.ToBase64String(png.ToArray());
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        png.Write(buffer);
        png.Write(type);
        png.Write(data);
        var crc = new Crc32();
        crc.Append(type);
        crc.Append(data);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc.GetCurrentHashAsUInt32());
        png.Write(buffer);
    }
}
