using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Koukan.Media.Rtp;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>内線 (SIP の TLS と Asterisk とのトランク) を組む</summary>
public static class PhoneServices
{
    public static void AddPhones(this IServiceCollection services, PhoneConfig config)
    {
        // 切った相手の終わり (長くて 32 秒) を待ってから止まる
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(40));
        services.AddSingleton(config);
        services.AddSingleton<ISipCredentials, PhoneCredentials>();
        services.AddSingleton(_ => new SipBans());
        services.AddSingleton(sp => new ServerCertificate(config, sp.GetRequiredService<ILogger<ServerCertificate>>()));
        services.AddSingleton(sp => new SipRegistrar(sp.GetRequiredService<ISipCredentials>(), sp.GetRequiredService<SipBans>(), "koukan"));
        services.AddSingleton<IRegistrar>(sp => sp.GetRequiredService<SipRegistrar>());
        services.AddSingleton(sp =>
        {
            var certificate = sp.GetRequiredService<ServerCertificate>();
            var tls = new TlsSipTransport(new IPEndPoint(IPAddress.Any, PhoneConfig.TlsPort), certificate.Host, certificate.Get,
                [config.ClientCa()], sp.GetRequiredService<SipBans>());
            var ua = new SipUserAgent([new UdpSipTransport(config.Trunk), tls], sp.GetRequiredService<SipRegistrar>());
            var log = sp.GetRequiredService<ILogger<SipUserAgent>>();
            ua.Error += ex => log.LogWarning(ex, "SIP の処理に失敗しました");
            sp.GetRequiredService<SipBans>().Banned += who => log.LogWarning("{Who} を締め出しました (認証の失敗が続いた)", who);
            return ua;
        });
        services.AddSingleton<ISipUserAgent>(sp => sp.GetRequiredService<SipUserAgent>());
        services.AddSingleton<IRtpSessionFactory>(_ => new RtpSessionFactory(config.RtpPorts.Min, config.RtpPorts.Max));
        services.AddHostedService<PhoneSwitch>();
    }
}

/// <summary>
/// TLS のサーバーの証明書。cert-manager が <c>tls.crt</c> を替えたら読み直す。
/// 読めないときはログに出して前のものを使う (TlsSipTransport の約束で投げない)
/// </summary>
public sealed class ServerCertificate
{
    readonly PhoneConfig config;
    readonly ILogger<ServerCertificate> log;
    readonly Lock gate = new();
    SslStreamCertificateContext current;
    DateTime written;

    public ServerCertificate(PhoneConfig config, ILogger<ServerCertificate> log)
    {
        this.config = config;
        this.log = log;
        // 起動のときに読めなければ、起動しない
        written = File.GetLastWriteTimeUtc(Path.Combine(config.SecretsDir, "tls.crt"));
        current = config.ServerCertificate();
        Host = current.TargetCertificate.GetNameInfo(X509NameType.DnsName, forIssuer: false) is { Length: > 0 } name ? name : config.LocalAddress.ToString();
    }

    /// <summary>Via と Contact に書く名前 (証明書の名前)</summary>
    public string Host { get; }

    public SslStreamCertificateContext Get()
    {
        lock (gate)
        {
            try
            {
                var now = File.GetLastWriteTimeUtc(Path.Combine(config.SecretsDir, "tls.crt"));
                if (now != written)
                {
                    // 読めなくても、次に替わるまでは読み直さない (つながりごとに警告を出さない)
                    written = now;
                    current = config.ServerCertificate();
                    log.LogInformation("TLS の証明書を読み直しました");
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "TLS の証明書を読み直せませんでした。前のものを使います");
            }
            return current;
        }
    }
}
