using System.Buffers.Binary;

namespace AccessQr.SharedKernel.Domain;

internal static class GuidV7
{
    private const ulong Variant = 1UL << 63;
    private const ulong RandomTailMask = (1UL << 62) - 1;
    private static readonly Lock Gate = new();
    private static long _lastTimestamp = -1;
    private static Guid _lastId;

    public static Guid NewId()
    {
        lock (Gate)
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (timestamp > _lastTimestamp)
                return StartMillisecond(timestamp);

            Span<byte> bytes = stackalloc byte[16];
            _lastId.TryWriteBytes(bytes, bigEndian: true, out _);
            var tail = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]) & RandomTailMask;
            if (tail == RandomTailMask)
                return StartMillisecond(_lastTimestamp + 1);

            BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], Variant | (tail + 1));
            return _lastId = new Guid(bytes, bigEndian: true);
        }
    }

    private static Guid StartMillisecond(long timestamp)
    {
        _lastTimestamp = timestamp;
        return _lastId = Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
    }
}
