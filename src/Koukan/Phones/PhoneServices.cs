using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Koukan.Calls;
using Koukan.Codecs;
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
        services.AddSingleton(sp => new SipRegistrar(sp.GetRequiredService<ISipCredentials>(), sp.GetRequiredService<SipBans>(), "koukan", DialPlan.IsEmergency));
        services.AddSingleton<IRegistrar>(sp => sp.GetRequiredService<SipRegistrar>());
        // 待ち受けは UA の後に閉じる (DI は作った順の逆に閉じる)。HGW の SIP は LAN の住所で待ち、HGW からだけ受ける
        services.AddSingleton(_ => new UdpSipTransport(new IPEndPoint(config.LineAddress, PhoneConfig.SipPort), config.HgwAddress, config.Dscp));
        services.AddSingleton(sp =>
        {
            var certificate = sp.GetRequiredService<ServerCertificate>();
            var credentials = sp.GetRequiredService<ISipCredentials>();
            // 外した端末の証明書は握手で断る (締め出しは SIP で 403。緊急通報は締め出し中でも通すので、ここでは見ない)
            return new TlsSipTransport(new IPEndPoint(IPAddress.Any, config.TlsPort), certificate.Host, certificate.Get,
                [config.ClientCa()], c => credentials.ExtensionOf(c) is not null);
        });
        services.AddSingleton(sp =>
        {
            // 網へは rport を付けず、セッションタイマと 100rel を使う (docs/architecture.md の段階 5)
            var ua = new SipUserAgent([sp.GetRequiredService<UdpSipTransport>(), sp.GetRequiredService<TlsSipTransport>()], sp.GetRequiredService<SipRegistrar>())
            {
                Rport = !config.Ngn,
                SessionTimers = config.Ngn,
                Prack = config.Ngn,
            };
            var log = sp.GetRequiredService<ILogger<SipUserAgent>>();
            ua.Error += ex => log.LogWarning(ex, "SIP の処理に失敗しました");
            sp.GetRequiredService<SipBans>().Banned += who => log.LogWarning("{Who} を締め出しました (認証の失敗が続いた)", who);
            return ua;
        });
        services.AddSingleton<ISipUserAgent>(sp => sp.GetRequiredService<SipUserAgent>());
        services.AddSingleton<IRtpSessionFactory>(_ => new RtpSessionFactory(config.RtpPorts.Min, config.RtpPorts.Max, config.Dscp));
        services.AddSingleton<OutsideLine>();
        services.AddSingleton<IFaxSessionFactory, FaxSessionFactory>();
        services.AddSingleton(sp => new EmergencyLog(sp.GetRequiredService<Data.Db>(), TimeProvider.System));
        services.AddSingleton<PhoneSwitch>();
        services.AddHostedService(sp => sp.GetRequiredService<PhoneSwitch>());
        services.AddHostedService<HgwRegistration>();
    }
}

/// <summary>HGW へ登録し続ける (<see cref="SipRegistration"/>)。登録できた・できなかったをログに出す</summary>
public sealed class HgwRegistration(SipUserAgent ua, PhoneConfig config, OutsideLine line, ILogger<HgwRegistration> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
    {
        var registration = ua.Register(config.Hgw);
        line.Registration = registration;
        var where = config.Ngn ? "網" : "HGW";
        registration.Changed += (ok, reason) =>
        {
            if (!ok)
            {
                log.LogWarning("{Where}に登録できません: {Reason}", where, LogText.Safe(reason));
                return;
            }
            log.LogInformation("{Where}に登録しました ({Reason})", where, LogText.Safe(reason));
            if (config.Ngn && !registration.OwnsNumber) log.LogWarning("網の P-Associated-URI に NGN_NUMBER がありません。番号の設定を確かめてください");
        };
        return registration.RunAsync(ct);
    }
}

/// <summary>外線 (HGW か網)。かける INVITE を作り、話している通話を数える (内線から・FAX の送信・着信)</summary>
public sealed class OutsideLine(PhoneConfig config)
{
    int calls;

    internal SipRegistration? Registration { get; set; }

    /// <summary>外線で話しているか。網に直接つなぐときは、この間の着信を 486 で断る (資料 7.3.1)</summary>
    public bool Busy => Volatile.Read(ref calls) > 0;

    /// <summary>外線の側の音 (μ-law の RTP/AVP。網の側の住所で開き、その住所を見せる)</summary>
    public async Task<MediaLeg> MediaAsync(IRtpSessionFactory rtp, CancellationToken ct) =>
        new(await rtp.OpenAsync(config.LineBind, ct), [UlawCodec.Codec], secure: false) { Address = config.LineAddress.ToString() };

    /// <summary>通話を数える。Dispose で戻す</summary>
    public IDisposable Use()
    {
        Interlocked.Increment(ref calls);
        return new Release(this);
    }

    /// <summary>
    /// 外線への INVITE。網へは 184・186 を外して Privacy で示し (資料 7.1.4、どちらも無ければ契約に任せる)、
    /// 登録の Service-Route を Route に入れる (RFC 3608)
    /// </summary>
    public SipInvite Invite(string number, string sdp)
    {
        var account = config.Hgw;
        string? privacy = null;
        if (config.Ngn && number.Length > 3 && number[..3] is "184" or "186")
        {
            privacy = number[..3] == "184" ? "id" : "none";
            number = number[3..];
        }
        return new SipInvite($"sip:{number}@{account.Host}", account.Peer, account.User, null, sdp, account, config.Ngn ? Registration?.ServiceRoute : null, privacy);
    }

    sealed class Release(OutsideLine line) : IDisposable
    {
        int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) Interlocked.Decrement(ref line.calls);
        }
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
