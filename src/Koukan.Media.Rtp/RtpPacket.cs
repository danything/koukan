using System.Buffers.Binary;

namespace Koukan.Media.Rtp;

/// <summary>RTP の固定の頭 (RFC 3550 5.1) のうち使うもの</summary>
internal readonly record struct RtpHeader(bool Marker, int PayloadType, ushort Sequence, uint Timestamp, uint Ssrc);

/// <summary>RTP の頭の読み書き。CSRC と拡張は読み飛ばし、送るときは付けない</summary>
internal static class RtpPacket
{
    /// <summary>送るパケットの頭の長さ (CSRC と拡張なし)</summary>
    public const int HeaderLength = 12;

    public static void Write(Span<byte> packet, in RtpHeader header)
    {
        packet[0] = 0x80;
        packet[1] = (byte)((header.Marker ? 0x80 : 0) | header.PayloadType);
        BinaryPrimitives.WriteUInt16BigEndian(packet[2..], header.Sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet[4..], header.Timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet[8..], header.Ssrc);
    }

    /// <summary>CSRC と拡張を含めた頭の長さ。版が 2 でない・短いなら false (SRTP で、中身を戻す前に使う)</summary>
    public static bool TryGetHeaderLength(ReadOnlySpan<byte> packet, out int length)
    {
        length = 0;
        if (packet.Length < HeaderLength || packet[0] >> 6 != 2) return false;
        var n = HeaderLength + (packet[0] & 0x0F) * 4;
        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < n + 4) return false;
            n += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(n + 2)..]) * 4;
        }
        if (n > packet.Length) return false;
        length = n;
        return true;
    }

    /// <summary>頭と中身 (詰め物を除く) を読む。壊れていれば false</summary>
    public static bool TryRead(ReadOnlySpan<byte> packet, out RtpHeader header, out Range payload)
    {
        header = default;
        payload = default;
        if (!TryGetHeaderLength(packet, out var start)) return false;
        var end = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            var padding = packet[^1];
            if (padding == 0 || padding > end - start) return false;
            end -= padding;
        }
        header = new RtpHeader(
            (packet[1] & 0x80) != 0,
            packet[1] & 0x7F,
            BinaryPrimitives.ReadUInt16BigEndian(packet[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[8..]));
        payload = start..end;
        return true;
    }
}
