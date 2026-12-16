using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Koukan.Phones;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

[TestClass]
public sealed class ServerCertificateTests
{
    /// <summary>手で進める時計</summary>
    sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [TestMethod]
    public void 中身が替われば一分以内に読み直し読めなければ前のものを使う()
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
        var time = new ManualTime();
        var certificate = new ServerCertificate(new PhoneConfig(["201"], [], IPAddress.Loopback, null, temp.Dir, (10000, 10039), IPAddress.Loopback, "3"), NullLogger<ServerCertificate>.Instance, time);
        Assert.AreEqual("pbx.example", certificate.Host);
        var first = certificate.Get();
        Assert.AreSame(first, certificate.Get());

        // つながりごとには見に行かない
        Write("pbx.example");
        Assert.AreSame(first, certificate.Get());
        time.Now += TimeSpan.FromMinutes(1);
        var second = certificate.Get();
        Assert.AreNotEqual(first.TargetCertificate.Thumbprint, second.TargetCertificate.Thumbprint);

        File.WriteAllText(temp.Path("tls.crt"), "壊れた");
        time.Now += TimeSpan.FromMinutes(1);
        Assert.AreSame(second, certificate.Get());
    }
}
