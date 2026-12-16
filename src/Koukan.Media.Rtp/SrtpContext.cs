using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Koukan.Media.Rtp;

/// <summary>
/// SRTP (RFC 3711) の片方向 (送るか受けるか)。AES_CM_128_HMAC_SHA1_80 だけ、鍵の導き (kdr は 0)、ROC、128 個の再送の窓。
/// MKI は使わない。SRTCP は扱わない (RTCP は送らず、届いても捨てる)。同時に呼ばない
/// </summary>
internal sealed class SrtpContext : IDisposable
{
    const int KeyLength = 16;
    const int SaltLength = 14;
    const int AuthKeyLength = 20;
    const int WindowSize = 128;

    /// <summary>認証の印の長さ (80 bit)</summary>
    const int TagLength = 10;

    readonly Aes _aes = Aes.Create();
    readonly byte[] _salt = new byte[SaltLength];
    readonly IncrementalHash _hmac;

    // 送る側: 自分の seq が一周したら ROC を進める
    uint _sendRoc;
    int _lastSentSeq = -1;

    // 受ける側: SSRC ごとに、受けた最大の index と、そこから 128 個の窓 (bit i が index - i を受けた印)
    readonly Dictionary<uint, (ulong Highest, UInt128 Window)> _received = [];

    public SrtpContext(SrtpKey key)
    {
        if (key.MasterKey.Length != KeyLength || key.MasterSalt.Length != SaltLength)
            throw new ArgumentException("SRTP の主鍵は 16 バイト、塩は 14 バイト", nameof(key));
        var sessionKey = new byte[KeyLength];
        Span<byte> authKey = stackalloc byte[AuthKeyLength];
        using (var master = Aes.Create())
        {
            master.Key = key.MasterKey;
            Derive(master, key.MasterSalt, 0, sessionKey);
            Derive(master, key.MasterSalt, 1, authKey);
            Derive(master, key.MasterSalt, 2, _salt);
        }
        _aes.Key = sessionKey;
        _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, authKey);
        CryptographicOperations.ZeroMemory(sessionKey);
        CryptographicOperations.ZeroMemory(authKey);
    }

    /// <summary>
    /// <paramref name="packet"/> の先頭 <paramref name="length"/> バイトの RTP を暗号にし、後ろに認証の印を足す。足した後の長さを返す。
    /// 自分で作った (頭は 12 バイト、seq が 1 ずつ進む) パケットだけを渡す
    /// </summary>
    public int Protect(Span<byte> packet, int length)
    {
        var seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (seq < _lastSentSeq) _sendRoc++;
        _lastSentSeq = seq;
        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        Crypt(packet[RtpPacket.HeaderLength..length], ssrc, ((ulong)_sendRoc << 16) | seq);
        Sign(packet[..length], _sendRoc, packet.Slice(length, TagLength));
        return length + TagLength;
    }

    /// <summary>
    /// 届いた SRTP を確かめて中身を戻す。偽物・再送・古すぎるものは false。戻した RTP の長さを <paramref name="length"/> に、
    /// その SSRC でいちばん新しいものなら <paramref name="newest"/> に true を返す (遅れて届いたものは false)
    /// </summary>
    public bool Unprotect(Span<byte> packet, out int length, out bool newest)
    {
        newest = false;
        length = 0;
        var rtpLength = packet.Length - TagLength;
        if (rtpLength < RtpPacket.HeaderLength || !RtpPacket.TryGetHeaderLength(packet[..rtpLength], out var headerLength)) return false;
        var seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);

        // index の見積もり (RFC 3711 3.3.1)。初めての SSRC は ROC を 0 とする
        var known = _received.TryGetValue(ssrc, out var state);
        long index = seq;
        if (known)
        {
            var roc = (long)(state.Highest >> 16);
            var last = (ushort)state.Highest;
            var v = last < 0x8000
                ? (seq - last > 0x8000 ? roc - 1 : roc)
                : (last - 0x8000 > seq ? roc + 1 : roc);
            if (v < 0 || v > uint.MaxValue) return false;
            index = (v << 16) | seq;
            if ((ulong)index <= state.Highest)
            {
                var behind = state.Highest - (ulong)index;
                if (behind >= WindowSize || ((state.Window >> (int)behind) & 1) != 0) return false;
            }
        }

        Span<byte> tag = stackalloc byte[AuthKeyLength];
        Sign(packet[..rtpLength], (uint)(index >> 16), tag);
        if (!CryptographicOperations.FixedTimeEquals(tag[..TagLength], packet.Slice(rtpLength, TagLength))) return false;
        Crypt(packet[headerLength..rtpLength], ssrc, (ulong)index);

        newest = !known || (ulong)index > state.Highest;
        if (!known) state = ((ulong)index, 1);
        else if ((ulong)index > state.Highest)
        {
            var ahead = (ulong)index - state.Highest;
            state = ((ulong)index, (ahead >= WindowSize ? 0 : state.Window << (int)ahead) | 1);
        }
        else state.Window |= UInt128.One << (int)(state.Highest - (ulong)index);
        _received[ssrc] = state;
        length = rtpLength;
        return true;
    }

    /// <summary>中身に AES-CM の鍵の列を XOR する。IV = 塩·2^16 ⊕ SSRC·2^64 ⊕ index·2^16 (RFC 3711 4.1.1)</summary>
    void Crypt(Span<byte> payload, uint ssrc, ulong index)
    {
        Span<byte> iv = stackalloc byte[16];
        _salt.CopyTo(iv);
        iv[4] ^= (byte)(ssrc >> 24);
        iv[5] ^= (byte)(ssrc >> 16);
        iv[6] ^= (byte)(ssrc >> 8);
        iv[7] ^= (byte)ssrc;
        for (var i = 0; i < 6; i++) iv[8 + i] ^= (byte)(index >> (40 - i * 8));
        Span<byte> stream = stackalloc byte[(payload.Length + 15) & ~15];
        Keystream(_aes, iv, stream);
        for (var i = 0; i < payload.Length; i++) payload[i] ^= stream[i];
    }

    /// <summary>HMAC-SHA1 (RTP のパケット ‖ ROC) の頭を <paramref name="tag"/> の長さだけ書く</summary>
    void Sign(ReadOnlySpan<byte> rtp, uint roc, Span<byte> tag)
    {
        Span<byte> rocBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rocBytes, roc);
        Span<byte> hash = stackalloc byte[AuthKeyLength];
        _hmac.AppendData(rtp);
        _hmac.AppendData(rocBytes);
        _hmac.GetHashAndReset(hash);
        hash[..tag.Length].CopyTo(tag);
    }

    /// <summary>AES-CM の鍵の列。IV の下 16 bit を 0, 1, 2, ... と数える (RFC 3711 4.1.1)。<paramref name="output"/> は 16 の倍数</summary>
    internal static void Keystream(Aes aes, ReadOnlySpan<byte> iv, Span<byte> output)
    {
        for (var block = 0; block * 16 < output.Length; block++)
        {
            var counter = output.Slice(block * 16, 16);
            iv.CopyTo(counter);
            BinaryPrimitives.WriteUInt16BigEndian(counter[14..], (ushort)(BinaryPrimitives.ReadUInt16BigEndian(iv[14..]) + block));
        }
        aes.EncryptEcb(output, output, PaddingMode.None);
    }

    /// <summary>主鍵から 1 つの鍵を導く (RFC 3711 4.3。kdr は 0 なので index の項は 0)。label は 0 が暗号の鍵、1 が認証の鍵、2 が塩</summary>
    internal static void Derive(Aes master, ReadOnlySpan<byte> masterSalt, byte label, Span<byte> output)
    {
        Span<byte> iv = stackalloc byte[16];
        masterSalt.CopyTo(iv);
        iv[7] ^= label;
        Span<byte> stream = stackalloc byte[(output.Length + 15) & ~15];
        Keystream(master, iv, stream);
        stream[..output.Length].CopyTo(output);
    }

    public void Dispose()
    {
        _aes.Dispose();
        _hmac.Dispose();
    }
}
