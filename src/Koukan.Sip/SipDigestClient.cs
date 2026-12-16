using System.Security.Cryptography;

namespace Koukan.Sip;

/// <summary>HGW などの登録先。UDP で登録し、INVITE も送る</summary>
/// <param name="Server">登録先の住所とポート</param>
/// <param name="User">内線番号。認証のユーザー名と、REGISTER の From・To・Contact のユーザー (INVITE の From は呼ぶ側が FromUser で渡す)</param>
/// <param name="Password">パスワード。認証のたびに受け取りの中で呼ぶので軽く (小さなファイルを読むだけ。秘密を替えれば起動し直さずに効く)。無ければ null</param>
/// <param name="Domain">URI に書くドメイン (ひかり電話の網)。無ければ登録先の住所</param>
public sealed record SipAccount(System.Net.IPEndPoint Server, string User, Func<string?> Password, string? Domain = null)
{
    /// <summary>INVITE と REGISTER の送り先</summary>
    public SipPeer Peer => new(SipTransportKind.Udp, Server);

    /// <summary>Request-URI と To に書く住所かドメイン (5060 ならポートを書かない)</summary>
    public string Host => Domain ?? (Server.Port == 5060
        ? Server.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{Server.Address}]" : Server.Address.ToString()
        : Server.ToString());
}

/// <summary>ダイジェスト認証の答える側 (RFC 3261 の 22 章、RFC 2617 の MD5。qop は auth か無し)</summary>
internal static class SipDigestClient
{
    /// <summary>
    /// 401 の WWW-Authenticate か 407 の Proxy-Authenticate に答える Authorization・Proxy-Authorization の値。
    /// 答えられない問い (MD5 でない・qop が auth-int だけ) やパスワードが無ければ null
    /// </summary>
    public static string? Answer(string challenge, string method, string uri, string user, string? password)
    {
        if (password is null || SipDigest.ParseCredentials(challenge) is not { } c
            || !c.TryGetValue("realm", out var realm) || !c.TryGetValue("nonce", out var nonce)) return null;
        if (c.TryGetValue("algorithm", out var alg) && !alg.Equals("MD5", StringComparison.OrdinalIgnoreCase)) return null;
        var qops = c.TryGetValue("qop", out var q) ? q.Split(',', StringSplitOptions.TrimEntries) : null;
        if (qops is not null && !qops.Contains("auth")) return null;
        var ha1 = SipDigest.Md5($"{user}:{realm}:{password}");
        var ha2 = SipDigest.Md5($"{method}:{uri}");
        var value = $"Digest username={SipUserAgent.Quote(user)}, realm={SipUserAgent.Quote(realm)}, nonce={SipUserAgent.Quote(nonce)}, uri={SipUserAgent.Quote(uri)}, algorithm=MD5";
        if (qops is null) value += $", response=\"{SipDigest.Md5($"{ha1}:{nonce}:{ha2}")}\"";
        else
        {
            // nonce ごとに 1 回だけ使う (次の要求はまた問いを受ける) ので nc は 1
            var cnonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            value += $", response=\"{SipDigest.Md5($"{ha1}:{nonce}:00000001:{cnonce}:auth:{ha2}")}\", qop=auth, nc=00000001, cnonce=\"{cnonce}\"";
        }
        return c.TryGetValue("opaque", out var opaque) ? value + $", opaque={SipUserAgent.Quote(opaque)}" : value;
    }

    /// <summary>401・407 の応答から、次の要求に付けるヘッダーの名前と値。答えられなければ null</summary>
    public static (string Name, string Value)? Authorize(SipMessage response, string method, string uri, SipAccount account)
    {
        var proxy = response.StatusCode == 407;
        string? password;
        try
        {
            password = account.Password();
        }
        catch (Exception)
        {
            // 秘密のファイルが読めないなど。答えられないものとして扱う (登録は後で試し直す)
            return null;
        }
        // 問いが並んでいれば (SHA-256 と MD5 など)、答えられる最初のもの
        return response.Headers.GetAll(proxy ? "Proxy-Authenticate" : "WWW-Authenticate")
            .Select(challenge => Answer(challenge, method, uri, account.User, password)).FirstOrDefault(v => v is not null) is { } value
            ? (proxy ? "Proxy-Authorization" : "Authorization", value) : null;
    }
}
