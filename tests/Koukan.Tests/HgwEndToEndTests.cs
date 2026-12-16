using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Media.Rtp;
using Koukan.Phones;
using Koukan.Sip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>
/// 通し: 本物の koukan (SIP・RTP・spandsp) を、偽の HGW (UDP、ダイジェスト認証を求める) と偽の内線 (TLS とクライアント証明書・SRTP) で挟む。
/// 住所はテストごとに分け (<see cref="Net"/>)、並べて動かす
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
public sealed partial class HgwEndToEndTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    const string HgwPassword = "test-hgw-password";
    const string PhonePassword = "test-phone-password";

    /// <summary>RTP の 20 ms の時計を 5 倍に速める (留守電と FAX の音は枚数で数えるので、手順は実時間と同じ)</summary>
    static readonly FastTime Clock = new(5);

    /// <summary>テストごとの住所。koukan は 127.0.n.1 (SIP は 5060/UDP)、HGW は 127.0.n.2 (5060/UDP)、内線は 127.0.n.3。内線の TLS は 15060 + n</summary>
    sealed record Net(int N)
    {
        public IPAddress Koukan { get; } = IPAddress.Parse($"127.0.{N}.1");
        public IPAddress Hgw { get; } = IPAddress.Parse($"127.0.{N}.2");
        public IPAddress Phone { get; } = IPAddress.Parse($"127.0.{N}.3");
        public int TlsPort => 15060 + N;
    }

    /// <summary>koukan を立て、偽の HGW と内線を用意する</summary>
    sealed class Rig : IAsyncDisposable
    {
        public required Net Net { get; init; }
        public required AppHost Host { get; init; }
        public required FakeHgw Hgw { get; init; }
        public required string Dir { get; init; }
        public CallLog Log => Host.App.Services.GetRequiredService<CallLog>();
        public string Spool => Host.Config.Calls.SpoolDir;
        public required X509Certificate2 Ca { get; init; }
        public required X509Certificate2 Phone201 { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Hgw.DisposeAsync();
            Directory.Delete(Dir, recursive: true);
        }

        public Task<TestPhone> PhoneAsync(CancellationToken ct) => TestPhone.ConnectAsync(Phone201, Ca, Net, ct);

        /// <summary>登録を済ませた内線</summary>
        public async Task<TestPhone> RegisteredPhoneAsync(CancellationToken ct)
        {
            await Hgw.RegisteredAsync(ct);
            var phone = await PhoneAsync(ct);
            await phone.RegisterAsync(ct);
            return phone;
        }

        /// <summary>HGW の側の RTP (μ-law)</summary>
        public async Task<MediaLeg> HgwMediaAsync(CancellationToken ct) =>
            new(await Hgw.Rtp.OpenAsync(Net.Hgw, ct), [UlawCodec.Codec], secure: false) { Address = Net.Hgw.ToString() };

        /// <summary>内線の側の RTP (SRTP)</summary>
        public async Task<MediaLeg> PhoneMediaAsync(CancellationToken ct) =>
            new(await Hgw.Rtp.OpenAsync(Net.Phone, ct), AudioCodecs.Preferred, secure: true) { Address = Net.Phone.ToString() };

        public async Task<Call> OutcomeAsync(string? id, Func<Call, bool> done, CancellationToken ct)
        {
            for (var i = 0; i < 1200; i++)
            {
                var call = id is null ? Log.List().FirstOrDefault() : Log.Get(id);
                if (call is not null && done(call)) return call;
                await Task.Delay(50, ct);
            }
            throw new AssertFailedException($"履歴が決まりませんでした: {(id is null ? Log.List().FirstOrDefault() : Log.Get(id))?.Outcome}");
        }
    }

    async Task<Rig> StartAsync(Net net)
    {
        var dir = Directory.CreateTempSubdirectory("koukan-e2e-").FullName;
        var secrets = Directory.CreateDirectory(Path.Combine(dir, "sip")).FullName;
        var ca = Ca();
        var server = Issue(ca, "koukan.test", server: true);
        var phone = Issue(ca, "201", server: false);
        await File.WriteAllTextAsync(Path.Combine(secrets, "tls.crt"), server.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "tls.key"), server.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "client-ca.crt"), ca.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "cert-201.crt"), phone.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "password-201"), PhonePassword, Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "hgw-password"), HgwPassword, Ct);
        // 案内は 1.5 秒 (時計を速めて 0.3 秒)。HGW の側が答えを受けるまでに、ピーが流れ終わらないように
        var greeting = Path.Combine(dir, "greeting.ulaw");
        await File.WriteAllBytesAsync(greeting, Enumerable.Repeat(Ulaw.Encode(0), 12_000).ToArray(), Ct);
        // FAX に描く子の代わりに、用意した TIFF を写す
        var tiff = Path.Combine(dir, "send.tif");
        TestTiff.Write(tiff, pages: 1);

        var hgw = new FakeHgw(net);
        var host = await AppHost.StartAsync(Ct,
            c => c with
            {
                Phones = new PhoneConfig(["201"], ["201"], net.Koukan, null, secrets, (10000, 10039), net.Hgw, "3") { TlsPort = net.TlsPort },
                Calls = c.Calls with { RingTimeout = TimeSpan.FromSeconds(3), Greeting = greeting },
            },
            b =>
            {
                // RTP は koukan の住所で開く (本番は全部の住所で待つが、ここで送り元を 127.0.0.1 にすると HGW が受けない)
                b.Services.AddSingleton<IRtpSessionFactory>(new BoundRtp(new RtpSessionFactory(10000, 10039, time: Clock), net.Koukan));
                b.Services.AddSingleton(new FaxRenderer("/bin/sh", ["-c", $"""cp "{tiff}" "$2"; echo "page 1" """, "sh"], TimeSpan.FromSeconds(5), NullLogger<FaxRenderer>.Instance));
            });
        return new Rig { Net = net, Host = host, Hgw = hgw, Dir = dir, Ca = ca, Phone201 = phone };
    }

    /// <summary>RTP を決めた住所で開く</summary>
    sealed class BoundRtp(IRtpSessionFactory inner, IPAddress address) : IRtpSessionFactory
    {
        public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct) => inner.OpenAsync(address, ct);
    }

    static X509Certificate2 Ca()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=koukan e2e CA", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    static X509Certificate2 Issue(X509Certificate2 ca, string name, bool server)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], false));
        if (server)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            req.CertificateExtensions.Add(san.Build());
        }
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), ca.NotAfter, RandomNumberGenerator.GetBytes(8));
        // SslStream は鍵を持つ証明書を PFX から作ったものでないと使えないことがあるので、作り直す
        return X509CertificateLoader.LoadPkcs12(cert.CopyWithPrivateKey(key).Export(X509ContentType.Pfx), null);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task HGWに登録し着信と緊急通報を内線とつなぎ音が両方へ渡る()
    {
        // 登録 (401 に答える)
        await using var rig = await StartAsync(new Net(1));
        await using var phone = await rig.RegisteredPhoneAsync(Ct);

        // HGW から着信。内線が出て、音が両方へ渡る
        await using var hgwMedia = await rig.HgwMediaAsync(Ct);
        var incoming = await rig.Hgw.InviteAsync("0312345678", hgwMedia.Offer(), Ct);
        var invite = await phone.NextRequestAsync("INVITE", Ct);
        Assert.AreEqual("0312345678", SipSyntax.ParseUri(SipSyntax.ParseNameAddr(invite.Headers.Get("From")!)!.Uri)!.User);
        await using var phoneMedia = await rig.PhoneMediaAsync(Ct);
        await phone.AnswerAsync(invite, phoneMedia.Answer(Encoding.UTF8.GetString(invite.Body.Span))!, Ct);
        var ok = await rig.Hgw.FinalAsync(incoming, Ct);
        Assert.AreEqual(200, ok.StatusCode);
        Assert.IsTrue(hgwMedia.ApplyAnswer(Encoding.UTF8.GetString(ok.Body.Span)));
        await rig.Hgw.AckAsync(incoming, ok, Ct);
        await BothWaysAsync(hgwMedia.Rtp, phoneMedia.Rtp);
        await rig.Hgw.ByeAsync(incoming, ok, Ct);
        await phone.NextRequestAsync("BYE", Ct);
        var answered = await rig.OutcomeAsync(null, c => c.EndedAt is not null, Ct);
        Assert.AreEqual(Outcomes.Answered, answered.Outcome);
        Assert.AreEqual("201", answered.AnsweredBy);

        // 内線から 110。HGW へ 407 に答えて出し、時刻を残す
        await using var callerMedia = await rig.PhoneMediaAsync(Ct);
        var outgoing = await phone.InviteAsync("110", callerMedia.Offer(), Ct);
        var (hgwInvite, account) = await rig.Hgw.NextAuthorizedInviteAsync(Ct);
        Assert.AreEqual($"sip:110@{rig.Net.Hgw}", hgwInvite.RequestUri);
        Assert.AreEqual("3", account);
        Assert.IsTrue(rig.Host.App.Services.GetRequiredService<EmergencyLog>().Recent());
        await using var hgwSide = await rig.HgwMediaAsync(Ct);
        await rig.Hgw.AnswerAsync(hgwInvite, hgwSide.Answer(Encoding.UTF8.GetString(hgwInvite.Body.Span))!, Ct);
        var answer = await phone.FinalAsync(outgoing, Ct);
        Assert.AreEqual(200, answer.StatusCode);
        Assert.IsTrue(callerMedia.ApplyAnswer(Encoding.UTF8.GetString(answer.Body.Span)));
        await phone.AckAsync(outgoing, answer, Ct);
        await BothWaysAsync(hgwSide.Rtp, callerMedia.Rtp);
        await phone.ByeAsync(outgoing, answer, Ct);
        await rig.Hgw.SendAsync(SipBuild.Response(await rig.Hgw.NextRequestAsync("BYE", Ct), 200), Ct);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task 内線が断ったら留守電に録る()
    {
        await using var rig = await StartAsync(new Net(2));
        await using var phone = await rig.RegisteredPhoneAsync(Ct);

        // 内線は話し中。出て案内とピーの後に録る
        await using (var media = await rig.HgwMediaAsync(Ct))
        {
            var call = await rig.Hgw.InviteAsync("0312345678", media.Offer(), Ct);
            await phone.RejectAsync(await phone.NextRequestAsync("INVITE", Ct), 486, Ct);
            var ok = await rig.Hgw.FinalAsync(call, Ct);
            Assert.IsTrue(media.ApplyAnswer(Encoding.UTF8.GetString(ok.Body.Span)));
            await rig.Hgw.AckAsync(call, ok, Ct);
            // 案内 (1.5 秒) とピー (1 kHz) を聞いてから、留守電として残る 1 秒より長く録れるまで話す (時計を速めているので、詰まると録れる長さが揺れる)
            Assert.IsGreaterThan(1000, await ExchangeAsync(media.Rtp, TimeSpan.FromSeconds(3), 0));
            var wav = Path.Combine(rig.Spool, "voicemail");
            for (var i = 0; i < 30 && !(Directory.Exists(wav) && Directory.EnumerateFiles(wav).Any(p => new FileInfo(p).Length > 16_044 + 8000)); i++)
                await ExchangeAsync(media.Rtp, TimeSpan.FromSeconds(1), 8000);
            await rig.Hgw.ByeAsync(call, ok, Ct);
        }
        var voicemail = await rig.OutcomeAsync(null, c => c.EndedAt is not null, Ct);
        Assert.AreEqual(Outcomes.Voicemail, voicemail.Outcome);
        Assert.IsGreaterThan(16_044, new FileInfo(Path.Combine(rig.Spool, voicemail.File!)).Length);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task 留守電に出たところでCNGを聞いたらFAXを受ける()
    {
        await using var rig = await StartAsync(new Net(3));
        await using var phone = await rig.RegisteredPhoneAsync(Ct);

        // 内線は話し中。留守電に出たところで送り手 (spandsp) が CNG を出す
        var tiff = Path.Combine(rig.Dir, "in.tif");
        TestTiff.Write(tiff, pages: 2);
        var hgwRtp = new LockstepRtp(rig.Net.Hgw);
        rig.Hgw.Bye += hgwRtp.HangUp;
        await using (var media = new MediaLeg(hgwRtp, [UlawCodec.Codec], secure: false) { Address = rig.Net.Hgw.ToString() })
        {
            var call = await rig.Hgw.InviteAsync("0312345679", media.Offer(), Ct);
            await phone.RejectAsync(await phone.NextRequestAsync("INVITE", Ct), 486, Ct);
            var ok = await rig.Hgw.FinalAsync(call, Ct);
            Assert.IsTrue(media.ApplyAnswer(Encoding.UTF8.GetString(ok.Body.Span)));
            await rig.Hgw.AckAsync(call, ok, Ct);
            var sent = await FaxCall.RunAsync(hgwRtp, new FaxSessionFactory().Create(new FaxOptions(tiff, Sending: true)), Ct);
            Assert.IsTrue(sent.Success, T30.Describe(sent.Code));
            // koukan が切る。BYE に答える (答えないと koukan は止まるときに応答を待つ)
            await rig.Hgw.SendAsync(SipBuild.Response(await rig.Hgw.NextRequestAsync("BYE", Ct), 200), Ct);
        }
        var fax = await rig.OutcomeAsync(null, c => c.EndedAt is not null, Ct);
        Assert.AreEqual(Outcomes.Fax, fax.Outcome);
        Assert.AreEqual(2, TestTiff.CountPages(Path.Combine(rig.Spool, fax.File!)));
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task FAXをHGWへ認証つきで送る()
    {
        await using var rig = await StartAsync(new Net(4));
        await rig.Hgw.RegisteredAsync(Ct);

        // HGW へ 407 に答えて INVITE し、出た相手 (spandsp) へ送る
        var id = await rig.Host.App.Services.GetRequiredService<FaxSender>().AcceptAsync("0451234567", "%PDF-1.4\n"u8.ToArray(), Ct);
        var (invite, account) = await rig.Hgw.NextAuthorizedInviteAsync(Ct);
        Assert.AreEqual($"sip:0451234567@{rig.Net.Hgw}", invite.RequestUri);
        Assert.AreEqual("3", account);
        var hgwRtp = new LockstepRtp(rig.Net.Hgw);
        rig.Hgw.Bye += hgwRtp.HangUp;
        await using (var media = new MediaLeg(hgwRtp, [UlawCodec.Codec], secure: false) { Address = rig.Net.Hgw.ToString() })
        {
            var sdp = media.Answer(Encoding.UTF8.GetString(invite.Body.Span))!;
            var received = Path.Combine(rig.Dir, "out.tif");
            var fax = FaxCall.RunAsync(hgwRtp, new FaxSessionFactory().Create(new FaxOptions(received, Sending: false)), Ct);
            await rig.Hgw.AnswerAsync(invite, sdp, Ct);
            var result = await fax;
            Assert.IsTrue(result.Success, T30.Describe(result.Code));
            Assert.AreEqual(1, TestTiff.CountPages(received));
        }
        var outbound = await rig.OutcomeAsync(id, c => c.Outcome != Outcomes.FaxSending, Ct);
        Assert.AreEqual(Outcomes.FaxSent, outbound.Outcome, outbound.Error);
        await rig.Hgw.SendAsync(SipBuild.Response(await rig.Hgw.NextRequestAsync("BYE", Ct), 200), Ct);
    }

    /// <summary>
    /// HGW の側の FAX の RTP (μ-law)。時計を持たず、koukan から 1 つ届いたら 1 枚を返す (時計のずれた相手との FAX は確かめない)。
    /// 切れた (<see cref="HangUp"/>) 後と、1 秒届かないときは、無音を返す。
    /// koukan から <see cref="LeadAfter"/> 枚届いたら、<see cref="Lead"/> 枚を先に送る。koukan の揺らぎの溜めが厚くなり、遅れても欠けない
    /// </summary>
    sealed class LockstepRtp : IRtpSession
    {
        const int LeadAfter = 10;
        const int Lead = 5;
        readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        readonly byte[] buffer = new byte[1500];
        readonly CancellationTokenSource hangup = new();
        RtpParameters? parameters;
        ushort seq;
        int received;
        int lead;
        uint timestamp;

        public LockstepRtp(IPAddress address)
        {
            socket.Bind(new IPEndPoint(address, 0));
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        }

        public IPEndPoint LocalEndPoint { get; }

        public ChannelReader<DtmfEvent> Dtmf { get; } = Channel.CreateUnbounded<DtmfEvent>().Reader;

        public void Configure(RtpParameters parameters)
        {
            if (this.parameters is { } old && !ReferenceEquals(old.Codec, parameters.Codec)) old.Codec.Dispose();
            this.parameters = parameters;
        }

        public async ValueTask ReadAsync(Memory<short> frame, CancellationToken ct)
        {
            if (lead > 0 || hangup.IsCancellationRequested)
            {
                if (lead > 0) lead--;
                frame.Span.Clear();
                return;
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, hangup.Token);
            wait.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                while (true)
                {
                    var n = await socket.ReceiveAsync(buffer, SocketFlags.None, wait.Token);
                    // 頭は 12 バイトと CSRC。音のペイロード型だけ読む
                    var head = 12 + 4 * (buffer[0] & 0x0F);
                    if (n <= head || parameters is not { } p || (buffer[1] & 0x7F) != p.PayloadType) continue;
                    p.Codec.Decode(buffer.AsSpan(head, n - head), frame.Span);
                    if (++received == LeadAfter) lead = Lead;
                    return;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                frame.Span.Clear();
            }
        }

        public void Send(ReadOnlySpan<short> frame)
        {
            if (parameters is not { } p) return;
            Span<byte> packet = stackalloc byte[12 + AudioFrame.MaxPayloadBytes];
            packet[0] = 0x80;
            packet[1] = (byte)p.PayloadType;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(packet[2..], seq++);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet[4..], timestamp);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet[8..], 0x48475721);
            timestamp += (uint)p.Codec.Info.TimestampStep;
            var length = 12 + p.Codec.Encode(frame, packet[12..]);
            socket.SendTo(packet[..length], SocketFlags.None, p.Remote);
        }

        /// <summary>BYE を受けた (この後は koukan から届かない)</summary>
        public void HangUp() => hangup.Cancel();

        public ValueTask SendDtmfAsync(char digit, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            socket.Dispose();
            parameters?.Codec.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>両側で 1 秒ほど音を出し合い、どちらにも届いたこと</summary>
    async Task BothWaysAsync(IRtpSession hgw, IRtpSession phone)
    {
        var a = ExchangeAsync(hgw, TimeSpan.FromSeconds(1.5), 8000);
        var b = ExchangeAsync(phone, TimeSpan.FromSeconds(1.5), 8000);
        Assert.IsGreaterThan(1000, await a, "HGW に内線の音が届かない");
        Assert.IsGreaterThan(1000, await b, "内線に HGW の音が届かない");
    }

    /// <summary>決めた長さだけ 440 Hz を送り (大きさ 0 なら無音)、届いた音のいちばん大きな値を返す</summary>
    async Task<int> ExchangeAsync(IRtpSession rtp, TimeSpan length, short level)
    {
        var frame = new short[AudioFrame.Samples];
        var send = new short[AudioFrame.Samples];
        var max = 0;
        var t = 0;
        for (var i = 0; i < length.TotalMilliseconds / 20; i++)
        {
            await rtp.ReadAsync(frame, Ct);
            foreach (var s in frame) max = Math.Max(max, Math.Abs((int)s));
            for (var j = 0; j < send.Length; j++, t++) send[j] = (short)(level * Math.Sin(2 * Math.PI * 440 * t / AudioFrame.SampleRate));
            rtp.Send(send);
        }
        return max;
    }

    /// <summary>
    /// 偽の HGW。127.0.n.2:5060/UDP で、REGISTER と INVITE に 401・407 を返し、答えを確かめる。
    /// 着信を作り (INVITE を koukan へ)、koukan からの INVITE に出る
    /// </summary>
    sealed class FakeHgw : IAsyncDisposable
    {
        readonly Net net;
        readonly UdpSipTransport transport;
        readonly SipDigest digest = new("hgw", TimeProvider.System);
        readonly List<SipMessage> inbox = [];
        readonly CancellationTokenSource stop = new();
        readonly Task loop;
        readonly SipPeer koukan;
        int registered;
        SipMessage? lastRegister;

        public RtpSessionFactory Rtp { get; } = new(20000, 20039, time: Clock);

        /// <summary>BYE が届いた</summary>
        public event Action? Bye;

        public FakeHgw(Net net)
        {
            this.net = net;
            transport = new(new IPEndPoint(net.Hgw, 5060));
            koukan = new(SipTransportKind.Udp, new IPEndPoint(net.Koukan, 5060));
            loop = Task.Run(LoopAsync);
        }

        async Task LoopAsync()
        {
            try
            {
                await foreach (var r in transport.Received.ReadAllAsync(stop.Token))
                {
                    var m = r.Message;
                    if (m.Method == "REGISTER")
                    {
                        Volatile.Write(ref lastRegister, m);
                        var ok = digest.Verify(m.Headers.Get("Authorization"), "REGISTER", u => u == "3" ? HgwPassword : null) == SipDigestResult.Ok;
                        var res = SipBuild.Response(m, ok ? 200 : 401);
                        if (ok)
                        {
                            res.Headers.Add("Contact", $"{m.Headers.Get("Contact")};expires=3600");
                            if (m.Headers.Get("Expires") != "0") Interlocked.Increment(ref registered);
                        }
                        else res.Headers.Add("WWW-Authenticate", digest.Challenge(stale: false));
                        await transport.SendAsync(res, koukan, stop.Token);
                        continue;
                    }
                    if (m.Method == "BYE") Bye?.Invoke();
                    lock (inbox) inbox.Add(m);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async Task RegisteredAsync(CancellationToken ct)
        {
            for (var i = 0; i < 200 && Volatile.Read(ref registered) == 0; i++) await Task.Delay(25, ct);
            Assert.AreNotEqual(0, Volatile.Read(ref registered), "HGW に登録されませんでした");
            // HGW へは段階 5 の網の作法を使わない (rport を付け、path を書かない)
            var register = Volatile.Read(ref lastRegister)!;
            Assert.Contains(";rport", register.Headers.Get("Via")!);
            Assert.IsNull(register.Headers.Get("Supported"));
        }

        async Task<SipMessage> TakeAsync(Func<SipMessage, bool> match, CancellationToken ct)
        {
            for (var i = 0; i < 400; i++)
            {
                lock (inbox)
                {
                    var found = inbox.FindIndex(m => match(m));
                    if (found >= 0)
                    {
                        var m = inbox[found];
                        inbox.RemoveAt(found);
                        return m;
                    }
                }
                await Task.Delay(25, ct);
            }
            throw new AssertFailedException("HGW に届きませんでした");
        }

        public Task<SipMessage> NextRequestAsync(string method, CancellationToken ct) => TakeAsync(m => m.Method == method, ct);

        public Task SendAsync(SipMessage m, CancellationToken ct) => transport.SendAsync(m, koukan, ct).AsTask();

        /// <summary>koukan からの INVITE。初めは 407 を返し、答えてきた INVITE と、そのユーザーを返す</summary>
        public async Task<(SipMessage Invite, string User)> NextAuthorizedInviteAsync(CancellationToken ct)
        {
            var first = await NextRequestAsync("INVITE", ct);
            var challenge = SipBuild.Response(first, 407, "h407");
            challenge.Headers.Add("Proxy-Authenticate", digest.Challenge(stale: false));
            await SendAsync(challenge, ct);
            await NextRequestAsync("ACK", ct);
            var again = await NextRequestAsync("INVITE", ct);
            Assert.AreEqual(SipDigestResult.Ok, digest.Verify(again.Headers.Get("Proxy-Authorization"), "INVITE", u => u == "3" ? HgwPassword : null));
            // HGW へは網の作法 (Privacy・P-Preferred-Identity・セッションタイマ・Route・100rel) を使わない
            foreach (var name in (string[])["Privacy", "P-Preferred-Identity", "Session-Expires", "Route", "Supported"]) Assert.IsNull(again.Headers.Get(name), name);
            var user = SipDigest.ParseCredentials(again.Headers.Get("Proxy-Authorization")!)!["username"];
            Assert.AreEqual("3", SipSyntax.ParseUri(SipSyntax.ParseNameAddr(again.Headers.Get("From")!)!.Uri)!.User);
            return (again, user);
        }

        /// <summary>koukan からの INVITE に 200 で出る (ACK を待つ)。BYE には 200 を返す</summary>
        public async Task AnswerAsync(SipMessage invite, string sdp, CancellationToken ct)
        {
            var ok = SipBuild.Response(invite, 200, "hgw-answer");
            ok.Headers.Add("Contact", $"<sip:hgw@{net.Hgw}:5060>");
            ok.Headers.Add("Content-Type", "application/sdp");
            ok.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(ok, ct);
            await NextRequestAsync("ACK", ct);
            _ = Task.Run(async () =>
            {
                var bye = await NextRequestAsync("BYE", CancellationToken.None);
                await SendAsync(SipBuild.Response(bye, 200), CancellationToken.None);
                lock (inbox) inbox.Add(bye);
            }, CancellationToken.None);
        }

        /// <summary>koukan へ着信を作る。番号は P-Asserted-Identity で渡す</summary>
        public async Task<SipMessage> InviteAsync(string number, string sdp, CancellationToken ct)
        {
            var m = new SipMessage { Method = "INVITE", RequestUri = $"sip:3@{net.Koukan}:5060" };
            m.Headers.Add("Via", $"SIP/2.0/UDP {net.Hgw}:5060;branch={SipBuild.NewBranch()}");
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", $"<sip:{number}@{net.Hgw}>;tag={SipBuild.NewTag()}");
            m.Headers.Add("To", $"<sip:3@{net.Koukan}>");
            m.Headers.Add("P-Asserted-Identity", $"<tel:{number}>");
            m.Headers.Add("Contact", $"<sip:hgw@{net.Hgw}:5060>");
            m.Headers.Add("Call-ID", SipBuild.NewCallId());
            m.Headers.Add("CSeq", "1 INVITE");
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(m, ct);
            return m;
        }

        /// <summary>着信への最終の応答 (1xx は読み捨てる)</summary>
        public Task<SipMessage> FinalAsync(SipMessage invite, CancellationToken ct) =>
            TakeAsync(m => !m.IsRequest && m.StatusCode >= 200 && m.Headers.Get("Call-ID") == invite.Headers.Get("Call-ID"), ct);

        public Task AckAsync(SipMessage invite, SipMessage ok, CancellationToken ct) => SendAsync(InDialog(invite, ok, "ACK", 1), ct);

        public async Task ByeAsync(SipMessage invite, SipMessage ok, CancellationToken ct)
        {
            var bye = InDialog(invite, ok, "BYE", 2);
            await SendAsync(bye, ct);
            await TakeAsync(m => !m.IsRequest && m.Headers.Get("Call-ID") == bye.Headers.Get("Call-ID") && SipBuild.CSeq(m).Method == "BYE", ct);
        }

        SipMessage InDialog(SipMessage invite, SipMessage ok, string method, uint cseq)
        {
            var m = new SipMessage { Method = method, RequestUri = SipSyntax.ParseNameAddr(ok.Headers.Get("Contact")!)!.Uri };
            m.Headers.Add("Via", $"SIP/2.0/UDP {net.Hgw}:5060;branch={SipBuild.NewBranch()}");
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", invite.Headers.Get("From")!);
            m.Headers.Add("To", ok.Headers.Get("To")!);
            m.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
            m.Headers.Add("CSeq", $"{cseq} {method}");
            return m;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await loop;
            await transport.DisposeAsync();
            stop.Dispose();
        }
    }

    /// <summary>偽の内線 201。TLS にクライアント証明書でつなぎ、REGISTER と INVITE は 401・407 にパスワードで答える</summary>
    sealed class TestPhone : IAsyncDisposable
    {
        readonly TcpClient tcp;
        readonly SslStream ssl;
        readonly List<SipMessage> inbox = [];
        readonly SemaphoreSlim write = new(1, 1);
        readonly Task loop;
        readonly string callTag = SipBuild.NewTag();
        uint cseq;

        TestPhone(TcpClient tcp, SslStream ssl)
        {
            this.tcp = tcp;
            this.ssl = ssl;
            loop = Task.Run(ReadLoopAsync);
        }

        IPEndPoint Local => (IPEndPoint)tcp.Client.LocalEndPoint!;

        string Via => $"SIP/2.0/TLS {Local.Address}:{Local.Port};branch={SipBuild.NewBranch()}";

        string ContactHeader => $"<sip:201@{Local.Address}:{Local.Port};transport=tls>";

        public static async Task<TestPhone> ConnectAsync(X509Certificate2 cert, X509Certificate2 ca, Net net, CancellationToken ct)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(new IPEndPoint(net.Koukan, net.TlsPort), ct);
            var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "koukan.test",
                ClientCertificates = [cert],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
                CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { ca }, RevocationMode = X509RevocationMode.NoCheck },
            }, ct);
            return new TestPhone(tcp, ssl);
        }

        async Task ReadLoopAsync()
        {
            var buffer = new List<byte>();
            var chunk = new byte[8192];
            try
            {
                while (true)
                {
                    var n = await ssl.ReadAsync(chunk);
                    if (n == 0) return;
                    buffer.AddRange(chunk.AsSpan(0, n));
                    while (true)
                    {
                        // キープアライブの空行は捨てる
                        while (buffer.Count >= 2 && buffer[0] == '\r' && buffer[1] == '\n') buffer.RemoveRange(0, 2);
                        var text = Encoding.UTF8.GetString([.. buffer]);
                        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (end < 0) break;
                        var head = Encoding.UTF8.GetByteCount(text[..(end + 4)]);
                        var length = text[..end].Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            .Select(p => int.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                        if (buffer.Count < head + length) break;
                        var message = SipWire.Parse([.. buffer.GetRange(0, head + length)], datagram: false);
                        buffer.RemoveRange(0, head + length);
                        if (message is not null)
                            lock (inbox) inbox.Add(message);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }

        async Task SendAsync(SipMessage m, CancellationToken ct)
        {
            await write.WaitAsync(ct);
            try
            {
                await ssl.WriteAsync(SipWire.Serialize(m), ct);
            }
            finally
            {
                write.Release();
            }
        }

        async Task<SipMessage> TakeAsync(Func<SipMessage, bool> match, CancellationToken ct)
        {
            for (var i = 0; i < 400; i++)
            {
                lock (inbox)
                {
                    var found = inbox.FindIndex(m => match(m));
                    if (found >= 0)
                    {
                        var m = inbox[found];
                        inbox.RemoveAt(found);
                        return m;
                    }
                }
                await Task.Delay(25, ct);
            }
            throw new AssertFailedException("内線に届きませんでした");
        }

        public Task<SipMessage> NextRequestAsync(string method, CancellationToken ct) => TakeAsync(m => m.Method == method, ct);

        Task<SipMessage> ResponseAsync(SipMessage request, CancellationToken ct) =>
            TakeAsync(m => !m.IsRequest && m.StatusCode >= 200 && m.Headers.Get("Call-ID") == request.Headers.Get("Call-ID") && SipBuild.CSeq(m) == SipBuild.CSeq(request), ct);

        SipMessage Request(string method, string uri, string callId, string to)
        {
            var m = new SipMessage { Method = method, RequestUri = uri };
            m.Headers.Add("Via", Via);
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", $"<sip:201@koukan.test>;tag={callTag}");
            m.Headers.Add("To", to);
            m.Headers.Add("Call-ID", callId);
            m.Headers.Add("CSeq", $"{++cseq} {method}");
            return m;
        }

        /// <summary>REGISTER を送って、401 なら 1 回答えて送り直す。最終の応答を返す</summary>
        async Task<SipMessage> SendAuthorizedAsync(Func<SipMessage> build, CancellationToken ct)
        {
            var m = build();
            await SendAsync(m, ct);
            var r = await ResponseAsync(m, ct);
            if (r.StatusCode is not (401 or 407)) return r;
            var again = build();
            var name = r.StatusCode == 401 ? "WWW-Authenticate" : "Proxy-Authenticate";
            again.Headers.Add(r.StatusCode == 401 ? "Authorization" : "Proxy-Authorization",
                SipDigestClient.Answer(r.Headers.Get(name)!, again.Method!, again.RequestUri!, "201", PhonePassword)!);
            await SendAsync(again, ct);

            return await ResponseAsync(again, ct);
        }


        public async Task RegisterAsync(CancellationToken ct)
        {
            var callId = SipBuild.NewCallId();
            var ok = await SendAuthorizedAsync(() =>
            {
                var m = Request("REGISTER", "sip:koukan.test", callId, "<sip:201@koukan.test>");
                m.Headers.Add("Contact", ContactHeader);
                m.Headers.Add("Expires", "600");
                return m;
            }, ct);
            Assert.AreEqual(200, ok.StatusCode);
        }

        /// <summary>INVITE を出す (内線はクライアント証明書で決まるので、問われない)</summary>
        public async Task<SipMessage> InviteAsync(string number, string sdp, CancellationToken ct)
        {
            var m = Request("INVITE", $"sip:{number}@koukan.test", SipBuild.NewCallId(), $"<sip:{number}@koukan.test>");
            m.Headers.Add("Contact", ContactHeader);
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(m, ct);
            return m;
        }

        /// <summary>外線への INVITE (緊急通報でなければ 407 が来る)。407 に ACK を返し、パスワードで答えて送り直したものを返す</summary>
        public async Task<SipMessage> InviteAuthorizedAsync(string number, string sdp, CancellationToken ct)
        {
            var callId = SipBuild.NewCallId();
            SipMessage Build()
            {
                var m = Request("INVITE", $"sip:{number}@koukan.test", callId, $"<sip:{number}@koukan.test>");
                m.Headers.Add("Contact", ContactHeader);
                m.Headers.Add("Content-Type", "application/sdp");
                m.Body = Encoding.UTF8.GetBytes(sdp);
                return m;
            }
            var first = Build();
            await SendAsync(first, ct);
            var challenge = await ResponseAsync(first, ct);
            Assert.AreEqual(407, challenge.StatusCode);
            var ack = new SipMessage { Method = "ACK", RequestUri = first.RequestUri };
            ack.Headers.Add("Via", first.Headers.Get("Via")!);
            ack.Headers.Add("Max-Forwards", "70");
            ack.Headers.Add("From", first.Headers.Get("From")!);
            ack.Headers.Add("To", challenge.Headers.Get("To")!);
            ack.Headers.Add("Call-ID", callId);
            ack.Headers.Add("CSeq", $"{SipBuild.CSeq(first).Number} ACK");
            await SendAsync(ack, ct);
            var again = Build();
            again.Headers.Add("Proxy-Authorization", SipDigestClient.Answer(challenge.Headers.Get("Proxy-Authenticate")!, "INVITE", again.RequestUri!, "201", PhonePassword)!);
            await SendAsync(again, ct);
            return again;
        }

        public Task<SipMessage> FinalAsync(SipMessage invite, CancellationToken ct) => ResponseAsync(invite, ct);

        SipMessage InDialog(SipMessage invite, SipMessage ok, string method, uint number)
        {
            var m = new SipMessage { Method = method, RequestUri = SipSyntax.ParseNameAddr(ok.Headers.Get("Contact")!)!.Uri };
            m.Headers.Add("Via", Via);
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", invite.Headers.Get("From")!);
            m.Headers.Add("To", ok.Headers.Get("To")!);
            m.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
            m.Headers.Add("CSeq", $"{number} {method}");
            return m;
        }

        public Task AckAsync(SipMessage invite, SipMessage ok, CancellationToken ct) => SendAsync(InDialog(invite, ok, "ACK", SipBuild.CSeq(invite).Number), ct);

        public async Task ByeAsync(SipMessage invite, SipMessage ok, CancellationToken ct, uint? number = null)
        {
            var bye = InDialog(invite, ok, "BYE", number ?? SipBuild.CSeq(invite).Number + 1);
            await SendAsync(bye, ct);
            Assert.AreEqual(200, (await ResponseAsync(bye, ct)).StatusCode);
        }

        /// <summary>かけた通話の中で re-INVITE (保留と戻し) を送り、200 に ACK を返す。答えを返す</summary>
        public async Task<SipMessage> ReInviteAsync(SipMessage invite, SipMessage ok, string sdp, uint number, CancellationToken ct)
        {
            var m = InDialog(invite, ok, "INVITE", number);
            m.Headers.Add("Contact", ContactHeader);
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(m, ct);
            var answer = await ResponseAsync(m, ct);
            Assert.AreEqual(200, answer.StatusCode);
            await SendAsync(InDialog(invite, ok, "ACK", number), ct);
            return answer;
        }

        /// <summary>着信に 180 と 200 で出て、ACK を待つ。BYE には 200 を返す</summary>
        public async Task AnswerAsync(SipMessage invite, string sdp, CancellationToken ct)
        {
            await SendAsync(SipBuild.Response(invite, 180, "phone"), ct);
            var ok = SipBuild.Response(invite, 200, "phone");
            ok.Headers.Add("Contact", ContactHeader);
            ok.Headers.Add("Content-Type", "application/sdp");
            ok.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(ok, ct);
            await NextRequestAsync("ACK", ct);
            _ = Task.Run(async () =>
            {
                var bye = await NextRequestAsync("BYE", CancellationToken.None);
                await SendAsync(SipBuild.Response(bye, 200), CancellationToken.None);
                lock (inbox) inbox.Add(bye);
            }, CancellationToken.None);
        }

        public async Task RejectAsync(SipMessage invite, int status, CancellationToken ct)
        {
            await SendAsync(SipBuild.Response(invite, status, "phone"), ct);
            await NextRequestAsync("ACK", ct);
        }

        public async ValueTask DisposeAsync()
        {
            await ssl.DisposeAsync();
            tcp.Dispose();
            await loop;
            write.Dispose();
        }
    }
}
