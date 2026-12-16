using System.Net;
using System.Security.Cryptography.X509Certificates;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>内線 (段階 3) の設定。Asterisk とのトランクは 127.0.0.1 の決まったポート (Asterisk の pjsip.conf の koukan と合わせる)</summary>
/// <param name="Extensions">内線の番号 (201 など)</param>
/// <param name="LocalAddress">LAN の中の内線に SDP で見せる住所 (ノードの住所)</param>
/// <param name="ExternalAddress">外 (SIPIS・携帯の網) の内線に見せる住所 (HGW の静的 IP マスカレード)。無ければ LAN の住所</param>
/// <param name="SecretsDir">TLS の証明書と鍵 (<c>tls.crt</c>・<c>tls.key</c>)、内線の証明書を出す CA (<c>client-ca.crt</c>)、パスワード (<c>password-&lt;内線&gt;</c>)</param>
/// <param name="RtpPorts">RTP のポートの範囲 (HGW で開ける。Asterisk の rtp.conf と重ねない)。Asterisk の側は同じ範囲を 127.0.0.1 で使う</param>
public sealed record PhoneConfig(IReadOnlyList<string> Extensions, IPAddress LocalAddress, IPAddress? ExternalAddress, string SecretsDir, (int Min, int Max) RtpPorts)
{
    /// <summary>内線の SIP の TLS</summary>
    public const int TlsPort = 5061;

    /// <summary>Asterisk の SIP (トランクの相手)</summary>
    public IPEndPoint Asterisk { get; } = new(IPAddress.Loopback, 5060);

    /// <summary>koukan のトランクの SIP (UDP)。127.0.0.1 だけで待つ</summary>
    public IPEndPoint Trunk { get; } = new(IPAddress.Loopback, 5070);

    public X509Certificate2 ServerCertificate() =>
        X509Certificate2.CreateFromPemFile(Path.Combine(SecretsDir, "tls.crt"), Path.Combine(SecretsDir, "tls.key"));

    public X509Certificate2 ClientCa() => X509CertificateLoader.LoadCertificateFromFile(Path.Combine(SecretsDir, "client-ca.crt"));
}

/// <summary>
/// 内線の資格 (<see cref="ISipCredentials"/>)。パスワードは <c>password-&lt;内線&gt;</c> を毎回読む (Secret を替えれば起動し直さずに効く)。
/// クライアント証明書は CN が内線の番号 (CA で確かめるのは Sip の TLS)
/// </summary>
public sealed class PhoneCredentials(PhoneConfig config) : ISipCredentials
{
    public string? Password(string extension)
    {
        if (!config.Extensions.Contains(extension)) return null;
        var path = Path.Combine(config.SecretsDir, $"password-{extension}");
        return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } password ? password : null;
    }

    public string? ExtensionOf(X509Certificate2 certificate) =>
        certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false) is { } cn && config.Extensions.Contains(cn) ? cn : null;
}
