using System.Buffers.Binary;

namespace VardyParty.Hosting;

/// <summary>
/// Binary frames on the local-service VPN tunnel. Byte 0 is 1, then a
/// big-endian stream id, then the payload. Matches the local-service relay.
/// </summary>
public static class VpnRelayFrames
{
    public const int MaxPayload = 32 * 1024;

    public static byte[] EncodeData(int streamId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
        {
            throw new ArgumentException($"VPN tunnel payload exceeds {MaxPayload} bytes.", nameof(payload));
        }

        var buffer = new byte[5 + payload.Length];
        buffer[0] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(1), (uint)streamId);
        payload.CopyTo(buffer.AsSpan(5));
        return buffer;
    }

    public static bool TryDecodeData(ReadOnlySpan<byte> frame, out int streamId, out byte[] payload)
    {
        streamId = 0;
        payload = [];
        if (frame.Length < 5 || frame[0] != 1)
        {
            return false;
        }

        streamId = (int)BinaryPrimitives.ReadUInt32BigEndian(frame[1..]);
        payload = frame[5..].ToArray();
        return true;
    }
}
