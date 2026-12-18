using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Koukan.Sip.Tests;

/// <summary>テストの CA と、それが出すサーバーと内線の証明書 (鍵はその場で作る)</summary>
sealed class TestCerts
{
    static readonly Lazy<TestCerts> shared = new(() => new TestCerts());

    public static TestCerts Shared => shared.Value;

    public X509Certificate2 Ca { get; }

    public X509Certificate2 Server { get; }

    /// <summary>内線 201 の証明書 (CN=201)</summary>
    public X509Certificate2 Phone201 { get; }

    public X509Certificate2 Phone202 { get; }

    /// <summary>ほかの CA が出した証明書 (CN=201)</summary>
    public X509Certificate2 Stranger { get; }

    TestCerts()
    {
        Ca = CreateCa("CN=koukan test CA");
        Server = Issue(Ca, "CN=koukan.test", "1.3.6.1.5.5.7.3.1");
        Phone201 = Issue(Ca, "CN=201", "1.3.6.1.5.5.7.3.2");
        Phone202 = Issue(Ca, "CN=202", "1.3.6.1.5.5.7.3.2");
        Stranger = Issue(CreateCa("CN=someone else"), "CN=201", "1.3.6.1.5.5.7.3.2");
    }

    static X509Certificate2 CreateCa(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    static X509Certificate2 Issue(X509Certificate2 ca, string name, string usage)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        if (name == "CN=koukan.test")
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("koukan.test");
            req.CertificateExtensions.Add(san.Build());
        }
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), RandomNumberGenerator.GetBytes(8));
        return cert.CopyWithPrivateKey(key);
    }
}

/// <summary>内線は証明書の指紋で引く (Removed に入れたものは外した端末)。パスワードは「pw-内線」</summary>
sealed class TestCredentials : ISipCredentials
{
    public HashSet<string> Removed { get; } = [];

    public string? Password(string extension) => extension is "201" or "202" ? "pw-" + extension : null;

    public string? ExtensionOf(X509Certificate2 certificate) =>
        Removed.Contains(certificate.Thumbprint) ? null
        : certificate.Thumbprint == TestCerts.Shared.Phone201.Thumbprint ? "201"
        : certificate.Thumbprint == TestCerts.Shared.Phone202.Thumbprint ? "202"
        : null;
}

/// <summary>手で進める時計</summary>
sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>内線の側のダイジェスト認証 (RFC 2617 の qop=auth)</summary>
static class DigestClient
{
    public static string Answer(string challenge, string user, string password, string method, string uri)
    {
        var c = SipDigest.ParseCredentials(challenge)!;
        var ha1 = SipDigest.Md5($"{user}:{c["realm"]}:{password}");
        var ha2 = SipDigest.Md5($"{method}:{uri}");
        const string cnonce = "0a4f113b";
        const string nc = "00000001";
        var response = SipDigest.Md5($"{ha1}:{c["nonce"]}:{nc}:{cnonce}:auth:{ha2}");
        return $"Digest username=\"{user}\", realm=\"{c["realm"]}\", nonce=\"{c["nonce"]}\", uri=\"{uri}\", response=\"{response}\", algorithm=MD5, cnonce=\"{cnonce}\", qop=auth, nc={nc}";
    }
}
