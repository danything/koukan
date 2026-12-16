using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Koukan.Phones;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

[TestClass]
public sealed class ServerCertificateTests
{
    [TestMethod]
    public void 中身が替われば読み直し読めなければ前のものを使う()
    {
        using var temp = new Temp();
        void Write(string name)
        {
            using var key = ECDsa.Create();
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            request.CertificateExtensions.Add(san.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllText(temp.Path("tls.crt"), cert.ExportCertificatePem());
            File.WriteAllText(temp.Path("tls.key"), key.ExportPkcs8PrivateKeyPem());
        }
        Write("pbx.example");
        var certificate = new ServerCertificate(new PhoneConfig(["201"], IPAddress.Loopback, null, temp.Dir, (10000, 10039)), NullLogger<ServerCertificate>.Instance);
        Assert.AreEqual("pbx.example", certificate.Host);
        var first = certificate.Get();
        Assert.AreSame(first, certificate.Get());

        Write("pbx.example");
        var second = certificate.Get();
        Assert.AreNotEqual(first.TargetCertificate.Thumbprint, second.TargetCertificate.Thumbprint);

        File.WriteAllText(temp.Path("tls.crt"), "壊れた");
        Assert.AreSame(second, certificate.Get());
    }
}
