using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>内線と HGW の設定</summary>
/// <param name="Extensions">内線の番号 (201 など)。着信で全部鳴らす</param>
/// <param name="OutboundExtensions">外線へかけてよい内線 (緊急通報は無くてもかけられる)</param>
/// <param name="LocalAddress">LAN の住所 (ノードの住所)。HGW の SIP (UDP) をここで待ち、LAN の相手には SDP でこれを見せる</param>
/// <param name="ExternalAddress">外 (SIPIS・携帯の網) の内線に見せる住所 (HGW の静的 IP マスカレード)。無ければ LAN の住所</param>
/// <param name="SecretsDir">TLS の証明書と鍵 (<c>tls.crt</c>・<c>tls.key</c>)、内線の証明書を出す CA (<c>client-ca.crt</c>)、内線のクライアント証明書 (<c>cert-&lt;内線&gt;.crt</c>)、パスワード (<c>password-&lt;内線&gt;</c>)、HGW のパスワード (<c>hgw-password</c>)</param>
/// <param name="RtpPorts">RTP のポートの範囲 (HGW で開ける)。HGW の側も同じ範囲から取る</param>
/// <param name="HgwAddress">HGW の住所 (SIP は 5060/UDP)。網に直接つなぐなら網の SIP サーバ</param>
/// <param name="HgwUser">HGW で作った内線番号。網に直接つなぐなら契約の番号</param>
/// <param name="NgnDomain">網に直接つなぐとき (段階 5) の SIP のドメイン。HGW の内線なら null</param>
/// <param name="NgnAddress">網に直接つなぐときの、ONU の側の自分の住所。網の SIP と RTP はここから</param>
public sealed record PhoneConfig(IReadOnlyList<string> Extensions, IReadOnlyList<string> OutboundExtensions, IPAddress LocalAddress, IPAddress? ExternalAddress,
    string SecretsDir, (int Min, int Max) RtpPorts, IPAddress HgwAddress, string HgwUser, string? NgnDomain = null, IPAddress? NgnAddress = null)
{
    /// <summary>内線の SIP の TLS のポート (テストで替える)</summary>
    public int TlsPort { get; init; } = 5061;

    /// <summary>HGW との SIP (UDP)</summary>
    public const int SipPort = 5060;

    /// <summary>ひかり電話の網に直接つなぐか (段階 5)</summary>
    public bool Ngn => NgnDomain is not null;

    /// <summary>網へ付ける DSCP (最優先クラス、UNI 本編の表 6-1)。HGW へは付けない</summary>
    public int Dscp => Ngn ? 46 : 0;

    /// <summary>外線 (HGW か網) の SIP と RTP の自分の住所</summary>
    public IPAddress LineAddress => NgnAddress ?? LocalAddress;

    /// <summary>外線の RTP を待つ住所。網へは網の側の住所から送る (HGW は今までどおりどこでも)</summary>
    public IPAddress LineBind => NgnAddress ?? IPAddress.Any;

    /// <summary>HGW (か網) への登録と INVITE の資格。パスワードは <c>hgw-password</c> を毎回読む (網は問わない前提で、無くてよい)</summary>
    public SipAccount Hgw => new(new IPEndPoint(HgwAddress, SipPort), HgwUser, () =>
    {
        var path = Path.Combine(SecretsDir, "hgw-password");
        return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } password ? password : null;
    }, NgnDomain);

    /// <summary>内線の SDP に書くこちらの住所。LAN の中の相手には LAN の住所、外 (SIPIS) からは外から見た住所</summary>
    public string AddressFor(SipPeer peer) =>
        (ExternalAddress is { } external && !IsPrivate(peer.EndPoint.Address) ? external : LocalAddress).ToString();

    static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && (b[1] & 0xC0) == 64);
    }

    /// <summary>サーバーの証明書。<c>tls.crt</c> の 2 つ目からは中間 CA として送る</summary>
    public SslStreamCertificateContext ServerCertificate()
    {
        var crt = Path.Combine(SecretsDir, "tls.crt");
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(crt);
        chain.RemoveAt(0);
        return SslStreamCertificateContext.Create(X509Certificate2.CreateFromPemFile(crt, Path.Combine(SecretsDir, "tls.key")), chain, offline: true);
    }

    public X509Certificate2 ClientCa() => X509CertificateLoader.LoadCertificateFromFile(Path.Combine(SecretsDir, "client-ca.crt"));
}

/// <summary>
/// 内線の資格 (<see cref="ISipCredentials"/>)。パスワードは <c>password-&lt;内線&gt;</c> を毎回読む (Secret を替えれば起動し直さずに効く)。
/// クライアント証明書は <c>cert-&lt;内線&gt;.crt</c> (端末ごとに並べてよい) の指紋で引く。起動のときに読む (外した端末は消して起動し直す)
/// </summary>
public sealed class PhoneCredentials : ISipCredentials
{
    readonly PhoneConfig config;
    readonly Dictionary<string, string> certificates = new(StringComparer.OrdinalIgnoreCase);

    public PhoneCredentials(PhoneConfig config)
    {
        this.config = config;
        foreach (var extension in config.Extensions)
        {
            var path = Path.Combine(config.SecretsDir, $"cert-{extension}.crt");
            if (!File.Exists(path)) continue;
            var pems = new X509Certificate2Collection();
            pems.ImportFromPemFile(path);
            foreach (var certificate in pems)
            {
                certificates[Thumbprint(certificate)] = extension;
                certificate.Dispose();
            }
        }
    }

    public string? Password(string extension)
    {
        if (!config.Extensions.Contains(extension)) return null;
        var path = Path.Combine(config.SecretsDir, $"password-{extension}");
        return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } password ? password : null;
    }

    public string? ExtensionOf(X509Certificate2 certificate) => certificates.GetValueOrDefault(Thumbprint(certificate));

    static string Thumbprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
}
