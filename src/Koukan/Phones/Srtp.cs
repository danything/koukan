using System.Security.Cryptography;
using Koukan.Media.Rtp;
using Koukan.Sdp;

namespace Koukan.Phones;

/// <summary>SDES (RFC 4568) の a=crypto と SRTP の鍵の行き来</summary>
public static class Srtp
{
    public const string Suite80 = "AES_CM_128_HMAC_SHA1_80";
    public const string Suite32 = "AES_CM_128_HMAC_SHA1_32";

    /// <summary>こちらの鍵を作る (主鍵 16 バイトと塩 14 バイト)</summary>
    public static SrtpKey NewKey(string suite) =>
        new(ParseSuite(suite) ?? throw new ArgumentException($"知らない suite: {suite}", nameof(suite)), RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(14));

    public static SdpCrypto ToCrypto(int tag, SrtpKey key) =>
        new(tag, key.Suite == SrtpSuite.AesCm128HmacSha1_80 ? Suite80 : Suite32, Convert.ToBase64String([.. key.MasterKey, .. key.MasterSalt]));

    /// <summary>相手の a=crypto から鍵を読む。知らない suite・読めない鍵・寿命や MKI の付いたものは null</summary>
    public static SrtpKey? FromCrypto(SdpCrypto crypto)
    {
        if (ParseSuite(crypto.Suite) is not { } suite) return null;
        // 「鍵と塩|寿命|MKI」。寿命と MKI は扱わない (Groundwire と Asterisk は付けない)
        if (crypto.KeyParams.Contains('|') || crypto.KeyParams.Contains(';')) return null;
        var bytes = new byte[30];
        if (!Convert.TryFromBase64String(crypto.KeyParams, bytes, out var written) || written != 30) return null;
        return new SrtpKey(suite, bytes[..16], bytes[16..]);
    }

    static SrtpSuite? ParseSuite(string suite) => suite switch
    {
        Suite80 => SrtpSuite.AesCm128HmacSha1_80,
        Suite32 => SrtpSuite.AesCm128HmacSha1_32,
        _ => null,
    };
}
