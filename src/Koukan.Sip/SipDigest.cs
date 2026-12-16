using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Koukan.Sip;

internal enum SipDigestResult
{
    /// <summary>合っている</summary>
    Ok,

    /// <summary>Authorization が無い (はじめの要求)。問いを返す</summary>
    Missing,

    /// <summary>答えは合っているが、nonce が古いかこちらのものでない (起動し直す前など)。stale=true で問い直す</summary>
    Stale,

    /// <summary>合わない (締め出しに数える)</summary>
    Failed,
}

/// <summary>
/// ダイジェスト認証の受ける側 (RFC 3261 の 22 章、RFC 2617 の MD5 と qop=auth)。
/// nonce は時刻と HMAC で作るので、覚えておかない。期限は 5 分 (nc を数えないので、その間は同じ答えを繰り返せる。TLS の中なので鍵を持つ相手だけ)
/// </summary>
internal sealed class SipDigest(string realm, TimeProvider time)
{
    static readonly TimeSpan NonceLifetime = TimeSpan.FromMinutes(5);

    readonly byte[] secret = RandomNumberGenerator.GetBytes(32);

    public string Realm => realm;

    /// <summary>WWW-Authenticate か Proxy-Authenticate の値</summary>
    public string Challenge(bool stale) =>
        $"Digest realm=\"{realm}\", nonce=\"{Nonce(time.GetUtcNow().ToUnixTimeSeconds())}\", algorithm=MD5, qop=\"auth\"" + (stale ? ", stale=true" : "");

    string Nonce(long seconds)
    {
        var ts = seconds.ToString(CultureInfo.InvariantCulture);
        return ts + "." + Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(ts)))[..32];
    }

    /// <summary>Authorization か Proxy-Authorization を確かめる。パスワードは username から引く (知らなければ null)</summary>
    public SipDigestResult Verify(string? authorization, string method, Func<string, string?> password, out string? username)
    {
        username = null;
        if (authorization is null) return SipDigestResult.Missing;
        var p = ParseCredentials(authorization);
        if (p is null || !p.TryGetValue("username", out username)) return SipDigestResult.Failed;
        // 別の realm への答え (設定の違い) はパスワードを試していないので、数えずに問い直す
        if (!p.TryGetValue("realm", out var r) || r != realm) return SipDigestResult.Missing;
        if (!p.TryGetValue("nonce", out var nonce) || !p.TryGetValue("uri", out var uri) || !p.TryGetValue("response", out var response)
            || p.GetValueOrDefault("qop") != "auth" || !p.TryGetValue("cnonce", out var cnonce) || !p.TryGetValue("nc", out var nc)
            || (p.TryGetValue("algorithm", out var alg) && !string.Equals(alg, "MD5", StringComparison.OrdinalIgnoreCase)))
            return SipDigestResult.Failed;
        if (password(username) is not { } pw) return SipDigestResult.Failed;
        var ha1 = Md5($"{username}:{realm}:{pw}");
        var ha2 = Md5($"{method}:{uri}");
        var expected = Md5($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(response.ToLowerInvariant())))
            return SipDigestResult.Failed;
        // 答えは合っている。こちらの出した nonce でない (起動し直す前のもの) か古ければ、問い直す
        var dot = nonce.IndexOf('.');
        if (dot < 0 || !long.TryParse(nonce.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Nonce(seconds)), Encoding.ASCII.GetBytes(nonce)))
            return SipDigestResult.Stale;
        var age = time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age > NonceLifetime || age < -TimeSpan.FromMinutes(1) ? SipDigestResult.Stale : SipDigestResult.Ok;
    }

    internal static string Md5(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));

    /// <summary>Digest a="b", c=d の形を読む。Digest でなければ null</summary>
    internal static Dictionary<string, string>? ParseCredentials(string value)
    {
        value = value.Trim();
        if (!value.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)) return null;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in SipSyntax.SplitList(value[7..]))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) return null;
            var v = part[(eq + 1)..].Trim();
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
            result[part[..eq].Trim()] = v;
        }
        return result;
    }
}
