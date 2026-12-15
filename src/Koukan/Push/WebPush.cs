using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Koukan.Push;

/// <summary>
/// Web Push の暗号と署名。どちらも .NET の暗号の API だけで書く (設計の「依存」)。
/// <list type="bullet">
/// <item>本文の暗号: RFC 8291 (Message Encryption for Web Push) の aes128gcm (RFC 8188)。レコードは 1 つ</item>
/// <item>送り手の証明: RFC 8292 (VAPID) の ES256 の JWT</item>
/// </list>
/// </summary>
public static class WebPush
{
    const int RecordSize = 4096;

    public static string Base64Url(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }

    /// <summary>P-256 の公開鍵を非圧縮の 65 バイト (0x04 || X || Y) にする</summary>
    public static byte[] PublicKey(ECParameters p) => [0x04, .. p.Q.X!, .. p.Q.Y!];

    /// <summary>P-256 の曲線の上の点か (購読を受けるときに確かめる)</summary>
    public static bool IsPublicKey(ReadOnlySpan<byte> key)
    {
        try
        {
            using var ecdh = ECDiffieHellman.Create(FromPublicKey(key));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    static ECParameters FromPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 65 || key[0] != 0x04) throw new ArgumentException("P-256 の非圧縮の公開鍵ではありません");
        return new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[1..33].ToArray(), Y = key[33..].ToArray() } };
    }

    /// <summary>
    /// 購読 (ブラウザの p256dh と auth) に宛てて本文を暗号にする。返すのは aes128gcm の本文 (頭 + 暗号)。
    /// <paramref name="sender"/> と <paramref name="salt"/> はテストで RFC 8291 の例を通すためのもの (ふだんは毎回作る)
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret, ReadOnlySpan<byte> plaintext, ECDiffieHellman? sender = null, byte[]? salt = null)
    {
        using var own = sender is null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var asKey = sender ?? own!;
        salt ??= RandomNumberGenerator.GetBytes(16);
        var asPublic = PublicKey(asKey.ExportParameters(false));

        using var ua = ECDiffieHellman.Create(FromPublicKey(uaPublic));
        var ecdhSecret = asKey.DeriveRawSecretAgreement(ua.PublicKey);

        // RFC 8291 3.3・3.4: 鍵の材料に auth と両方の公開鍵を混ぜる
        byte[] keyInfo = [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic];
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret.ToArray(), keyInfo);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        // 1 つきりのレコード。終わりの区切りは 0x02 (RFC 8188 2)
        if (plaintext.Length + 1 + 16 > RecordSize) throw new ArgumentException("本文が長すぎます (1 つのレコードに入りません)");
        byte[] padded = [.. plaintext, 0x02];
        var body = new byte[16 + 4 + 1 + asPublic.Length + padded.Length + 16];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), RecordSize);
        body[20] = (byte)asPublic.Length;
        asPublic.CopyTo(body, 21);
        var header = 21 + asPublic.Length;
        using var aes = new AesGcm(cek, 16);
        aes.Encrypt(nonce, padded, body.AsSpan(header, padded.Length), body.AsSpan(header + padded.Length, 16));
        return body;
    }

    /// <summary>VAPID の Authorization の値 (<c>vapid t=&lt;JWT&gt;, k=&lt;公開鍵&gt;</c>)。aud は送り先の origin</summary>
    public static string Vapid(ECDsa key, Uri endpoint, string subject, DateTimeOffset now)
    {
        var aud = endpoint.GetLeftPart(UriPartial.Authority);
        var header = Base64Url("""{"typ":"JWT","alg":"ES256"}"""u8);
        // aud と sub は URL なので、JSON の中で逃がす文字は入らない (" と \ は断る)
        if (aud.AsSpan().IndexOfAny("\"\\") >= 0 || subject.AsSpan().IndexOfAny("\"\\") >= 0) throw new ArgumentException("aud か sub に \" か \\ があります");
        var claims = Base64Url(Encoding.UTF8.GetBytes($$"""{"aud":"{{aud}}","exp":{{now.AddHours(12).ToUnixTimeSeconds()}},"sub":"{{subject}}"}"""));
        var input = $"{header}.{claims}";
        // ES256 の署名は r || s の 64 バイト (.NET の既定の IEEE P1363 の形)
        var signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return $"vapid t={input}.{Base64Url(signature)}, k={Base64Url(PublicKey(key.ExportParameters(false)))}";
    }
}
