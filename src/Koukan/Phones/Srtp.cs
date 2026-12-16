using System.Security.Cryptography;
using Koukan.Media.Rtp;
using Koukan.Sdp;

namespace Koukan.Phones;

/// <summary>SDES (RFC 4568) の a=crypto と SRTP の鍵の行き来。suite は AES_CM_128_HMAC_SHA1_80 だけ</summary>
public static class Srtp
{
    public const string Suite80 = "AES_CM_128_HMAC_SHA1_80";

    /// <summary>こちらの鍵を作る (主鍵 16 バイトと塩 14 バイト)</summary>
    public static SrtpKey NewKey() => new(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(14));

    public static SdpCrypto ToCrypto(int tag, SrtpKey key) => new(tag, Suite80, Convert.ToBase64String([.. key.MasterKey, .. key.MasterSalt]));

    /// <summary>相手の a=crypto から鍵を読む。ほかの suite・読めない鍵・短い寿命や MKI の付いたものは null</summary>
    public static SrtpKey? FromCrypto(SdpCrypto crypto)
    {
        if (crypto.Suite != Suite80) return null;
        // 「鍵と塩|寿命|MKI」。MKI と鍵の付け替えは扱わない。寿命は 2^31 以上 (1 つの通話では尽きない) なら読み捨てる
        if (crypto.KeyParams.Contains(';')) return null;
        var parts = crypto.KeyParams.Split('|');
        if (parts.Length > 2 || (parts.Length == 2 && !LongLifetime(parts[1]))) return null;
        var bytes = new byte[30];
        if (!Convert.TryFromBase64String(parts[0], bytes, out var written) || written != 30) return null;
        return new SrtpKey(bytes[..16], bytes[16..]);
    }

    static bool LongLifetime(string lifetime) =>
        lifetime.StartsWith("2^", StringComparison.Ordinal) && int.TryParse(lifetime.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 31 and <= 48;
}
