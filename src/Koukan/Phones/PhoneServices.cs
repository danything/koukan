using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Koukan.Calls;
using Koukan.Fax;
using Koukan.Media.Rtp;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>内線 (SIP の TLS) と HGW (UDP) を組む</summary>
public static class PhoneServices
{
    public static void AddPhones(this IServiceCollection services, PhoneConfig config)
    {
        services.AddSingleton(config);
        services.AddSingleton<ISipCredentials, PhoneCredentials>();
        services.AddSingleton(_ => new SipBans());
        services.AddSingleton(sp => new ServerCertificate(config, sp.GetRequiredService<ILogger<ServerCertificate>>()));
        services.AddSingleton(sp => new SipRegistrar(sp.GetRequiredService<ISipCredentials>(), sp.GetRequiredService<SipBans>(), "koukan"));
        services.AddSingleton<IRegistrar>(sp => sp.GetRequiredService<SipRegistrar>());
        // 待ち受けは UA の後に閉じる (DI は作った順の逆に閉じる)。HGW の SIP は LAN の住所で待ち、HGW からだけ受ける
        services.AddSingleton(_ => new UdpSipTransport(new IPEndPoint(config.LocalAddress, PhoneConfig.SipPort), config.HgwAddress));
        services.AddSingleton(sp =>
        {
            var certificate = sp.GetRequiredService<ServerCertificate>();
            var credentials = sp.GetRequiredService<ISipCredentials>();
            // 外した端末の証明書は握手で断る (締め出しは SIP で 403。緊急通報は締め出し中でも通すので、ここでは見ない)
            return new TlsSipTransport(new IPEndPoint(IPAddress.Any, PhoneConfig.TlsPort), certificate.Host, certificate.Get,
                [config.ClientCa()], c => credentials.ExtensionOf(c) is not null);
        });
        services.AddSingleton(sp =>
        {
            var ua = new SipUserAgent([sp.GetRequiredService<UdpSipTransport>(), sp.GetRequiredService<TlsSipTransport>()], sp.GetRequiredService<SipRegistrar>());
            var log = sp.GetRequiredService<ILogger<SipUserAgent>>();
            ua.Error += ex => log.LogWarning(ex, "SIP の処理に失敗しました");
            sp.GetRequiredService<SipBans>().Banned += who => log.LogWarning("{Who} を締め出しました (認証の失敗が続いた)", who);
            return ua;
        });
        services.AddSingleton<ISipUserAgent>(sp => sp.GetRequiredService<SipUserAgent>());
        services.AddSingleton<IRtpSessionFactory>(_ => new RtpSessionFactory(config.RtpPorts.Min, config.RtpPorts.Max));
        services.AddSingleton<IFaxSessionFactory, FaxSessionFactory>();
        services.AddSingleton(sp => new EmergencyLog(sp.GetRequiredService<Data.Db>(), TimeProvider.System));
        services.AddSingleton<PhoneSwitch>();
        services.AddHostedService(sp => sp.GetRequiredService<PhoneSwitch>());
        services.AddHostedService<HgwRegistration>();
    }
}

/// <summary>HGW へ登録し続ける (<see cref="SipRegistration"/>)。登録できた・できなかったをログに出す</summary>
public sealed class HgwRegistration(SipUserAgent ua, PhoneConfig config, ILogger<HgwRegistration> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
    {
        var registration = ua.Register(config.Hgw);
        registration.Changed += (ok, reason) =>
        {
            if (ok) log.LogInformation("HGW に登録しました ({Reason})", LogText.Safe(reason));
            else log.LogWarning("HGW に登録できません: {Reason}", LogText.Safe(reason));
        };
        return registration.RunAsync(ct);
    }
}

/// <summary>
/// TLS のサーバーの証明書。cert-manager が <c>tls.crt</c> を替えたら読み直す (Secret の volume はリンクを差し替えるので、時刻ではなく中身で見る)。
/// 読めないときはログに出して前のものを使う (TlsSipTransport の約束で投げない)
/// </summary>
public sealed class ServerCertificate
{
    /// <summary>tls.crt を見に行く間 (つながりごとに読んで計算しない。cert-manager は期限の何日も前に替える)</summary>
    static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    readonly PhoneConfig config;
    readonly ILogger<ServerCertificate> log;
    readonly TimeProvider time;
    readonly Lock gate = new();
    SslStreamCertificateContext current;
    byte[] written;
    long checkedAt;

    public ServerCertificate(PhoneConfig config, ILogger<ServerCertificate> log, TimeProvider? time = null)
    {
        this.config = config;
        this.log = log;
        this.time = time ?? TimeProvider.System;
        checkedAt = this.time.GetTimestamp();
        // 起動のときに読めなければ、起動しない
        written = Hash();
        current = config.ServerCertificate();
        Host = current.TargetCertificate.GetNameInfo(X509NameType.DnsName, forIssuer: false) is { Length: > 0 } name ? name : config.LocalAddress.ToString();
    }

    /// <summary>Via と Contact に書く名前 (証明書の名前)</summary>
    public string Host { get; }

    byte[] Hash() => SHA256.HashData(File.ReadAllBytes(Path.Combine(config.SecretsDir, "tls.crt")));

    public SslStreamCertificateContext Get()
    {
        lock (gate)
        {
            if (time.GetElapsedTime(checkedAt) < CheckInterval) return current;
            checkedAt = time.GetTimestamp();
            try
            {
                var hash = Hash();
                if (!hash.AsSpan().SequenceEqual(written))
                {
                    // 読めなくても、次に替わるまでは読み直さない (警告を出し続けない。Secret の volume は crt と key をまとめて替える)
                    written = hash;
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
