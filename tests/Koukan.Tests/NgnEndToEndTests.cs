using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
/// 段階 5 の通し: 本物の koukan を、偽の網 (127.0.5.2:5060/UDP) と偽の内線で挟む (住所は Net(5))。
/// 偽の網は docs/architecture.md の「段階 4 から変えること」の作法を守らせ、外れたら Assert で落とす。
/// 決まったポートを使うので、HGW の通しと同じクラスにして並べない
/// </summary>
public sealed partial class HgwEndToEndTests
{
    const string NgnDomain = "ngn.test";
    const string NgnNumber = "0300000000";

    static readonly Net NgnNet = new(5);

    /// <summary>koukan の網の側の住所 (内線の側の 127.0.5.1 と分ける)</summary>
    static readonly IPAddress NgnLocal = IPAddress.Parse("127.0.5.4");

    /// <summary>どこでも (Any) なら koukan の住所で、決めた住所ならそこで RTP を開く</summary>
    sealed class LineRtp(IRtpSessionFactory inner, IPAddress fallback) : IRtpSessionFactory
    {
        public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct) =>
            inner.OpenAsync(localAddress.Equals(IPAddress.Any) ? fallback : localAddress, ct);
    }

    sealed class NgnRig : IAsyncDisposable
    {
        public required AppHost Host { get; init; }
        public required FakeNgn Ngn { get; init; }
        public required string Dir { get; init; }
        public required Rig Base { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Ngn.DisposeAsync();
            Directory.Delete(Dir, recursive: true);
        }
    }

    async Task<NgnRig> StartNgnAsync()
    {
        var dir = Directory.CreateTempSubdirectory("koukan-ngn-").FullName;
        var secrets = Directory.CreateDirectory(Path.Combine(dir, "sip")).FullName;
        var ca = Ca();
        var server = Issue(ca, "koukan.test", server: true);
        var phone = Issue(ca, "201", server: false);
        await File.WriteAllTextAsync(Path.Combine(secrets, "tls.crt"), server.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "tls.key"), server.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "client-ca.crt"), ca.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "cert-201.crt"), phone.ExportCertificatePem(), Ct);
        await File.WriteAllTextAsync(Path.Combine(secrets, "password-201"), PhonePassword, Ct);
        var greeting = Path.Combine(dir, "greeting.ulaw");
        await File.WriteAllBytesAsync(greeting, Enumerable.Repeat(Ulaw.Encode(0), 12_000).ToArray(), Ct);
        var tiff = Path.Combine(dir, "send.tif");
        TestTiff.Write(tiff, pages: 1);

        var ngn = new FakeNgn();
        var host = await AppHost.StartAsync(Ct,
            c => c with
            {
                Phones = new PhoneConfig(["201"], ["201"], NgnNet.Koukan, null, secrets, (10000, 10039), NgnNet.Hgw, NgnNumber, NgnDomain, NgnLocal) { TlsPort = NgnNet.TlsPort },
                Calls = c.Calls with { RingTimeout = TimeSpan.FromSeconds(3), Greeting = greeting },
            },
            b =>
            {
                // 内線の側は koukan の住所 (127.0.5.1)、網の側は決めた住所 (LineBind) で開く
                b.Services.AddSingleton<IRtpSessionFactory>(new LineRtp(new RtpSessionFactory(10000, 10039, time: Clock), NgnNet.Koukan));
                b.Services.AddSingleton(new FaxRenderer("/bin/sh", ["-c", $"""cp "{tiff}" "$2"; echo "page 1" """, "sh"], TimeSpan.FromSeconds(5), NullLogger<FaxRenderer>.Instance));
            });
        // Rig は内線と履歴を使うためだけ (HGW は立てない)
        return new NgnRig { Host = host, Ngn = ngn, Dir = dir, Base = new Rig { Net = NgnNet, Host = host, Hgw = null!, Dir = dir, Ca = ca, Phone201 = phone } };
    }

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task 網に登録し着信発信緊急通報非通知FAXと話し中を網の作法で通す()
    {
        await using var rig = await StartNgnAsync();
        await rig.Ngn.RegisteredAsync(Ct);
        // 200 の P-Associated-URI に登録した番号がある
        var line = rig.Host.App.Services.GetRequiredService<OutsideLine>();
        for (var i = 0; i < 200 && line.Registration?.Registered != true; i++) await Task.Delay(25, Ct);
        Assert.IsTrue(line.Registration!.Registered && line.Registration.OwnsNumber);
        await using var phone = await rig.Base.PhoneAsync(Ct);
        await phone.RegisterAsync(Ct);

        // 網から着信。内線が出て、音が両方へ渡る。2xx はセッションタイマを書く
        await using var ngnMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
        var incoming = await rig.Ngn.InviteAsync("0312345678", NgnNumber, ngnMedia.Offer(), Ct);
        var invite = await phone.NextRequestAsync("INVITE", Ct);
        // セッションタイマは網の側だけ。内線との INVITE と 200 には書かない
        Assert.IsNull(invite.Headers.Get("Session-Expires"));
        await using var phoneMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Phone, Ct), AudioCodecs.Preferred, secure: true) { Address = NgnNet.Phone.ToString() };
        await phone.AnswerAsync(invite, phoneMedia.Answer(Encoding.UTF8.GetString(invite.Body.Span))!, Ct);
        var ok = await rig.Ngn.FinalAsync(incoming, Ct);
        Assert.AreEqual(200, ok.StatusCode);
        Assert.AreEqual("timer", ok.Headers.Get("Require"));
        Assert.AreEqual("1800;refresher=uac", ok.Headers.Get("Session-Expires"));
        Assert.IsTrue(ngnMedia.ApplyAnswer(Encoding.UTF8.GetString(ok.Body.Span)));
        await rig.Ngn.AckAsync(incoming, ok, Ct);
        await BothWaysAsync(ngnMedia.Rtp, phoneMedia.Rtp);

        // 話している間の 2 本目は鳴らさず 486。登録の Contact と番号かポートが違えば 404
        await using (var second = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() })
        {
            Assert.AreEqual(486, (await rig.Ngn.FinalAsync(await rig.Ngn.InviteAsync("0312345679", NgnNumber, second.Offer(), Ct), Ct)).StatusCode);
            Assert.AreEqual(404, (await rig.Ngn.FinalAsync(await rig.Ngn.InviteAsync("0312345679", "0399999999", second.Offer(), Ct), Ct)).StatusCode);
            Assert.AreEqual(404, (await rig.Ngn.FinalAsync(await rig.Ngn.InviteAsync("0312345679", NgnNumber, second.Offer(), Ct, port: 5070), Ct)).StatusCode);
        }
        await rig.Ngn.ByeAsync(incoming, ok, Ct);
        await phone.NextRequestAsync("BYE", Ct);
        Assert.AreEqual(Outcomes.Answered, (await rig.Base.OutcomeAsync(null, c => c.Number == "0312345678" && c.EndedAt is not null, Ct)).Outcome);

        // 受けられない申し出は 488 と Warning (IPv6 は 300、音声が無ければ 304、コーデックが合わなければ 305)
        foreach (var (media, warning) in new[]
        {
            ("c=IN IP6 2001:db8::1\r\nt=0 0\r\nm=audio 30000 RTP/AVP 0\r\n", "300"),
            ("c=IN IP4 127.0.5.2\r\nt=0 0\r\nm=video 30000 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n", "304"),
            ("c=IN IP4 127.0.5.2\r\nt=0 0\r\nm=audio 30000 RTP/AVP 8\r\na=rtpmap:8 PCMA/8000\r\n", "305"),
        })
        {
            var refused = await rig.Ngn.FinalAsync(await rig.Ngn.InviteAsync("0312340" + warning, NgnNumber, "v=0\r\no=- 1 1 IN IP4 127.0.5.2\r\ns=-\r\n" + media, Ct), Ct);
            Assert.AreEqual(488, refused.StatusCode, warning);
            Assert.StartsWith(warning + " ", refused.Headers.Get("Warning") ?? "", warning);
        }

        // 内線から 184 付きで発信。網へは 184 を外し Privacy: id、Route は登録の Service-Route
        await using (var callerMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Phone, Ct), AudioCodecs.Preferred, secure: true) { Address = NgnNet.Phone.ToString() })
        {
            var outgoing = await phone.InviteAuthorizedAsync("1840451234567", callerMedia.Offer(), Ct);
            var toNgn = rig.Ngn.NextInviteAsync(Ct, privacy: "id");
            var refusedOrNot = await Task.WhenAny(toNgn, phone.FinalAsync(outgoing, Ct));
            if (refusedOrNot != toNgn) Assert.Fail($"網へ出さずに内線へ {(await (Task<SipMessage>)refusedOrNot).StatusCode} を返した");
            var ngnInvite = await toNgn;
            Assert.AreEqual($"sip:0451234567@{NgnDomain}", ngnInvite.RequestUri);
            await using var ngnSide = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            // 網は信頼できる 183 で答え (PRACK を求める)、出る前の UPDATE でトーキの行き先を替える。2xx の SDP は 183 と同じで、見られない
            var ngnAnswer = ngnSide.Answer(Encoding.UTF8.GetString(ngnInvite.Body.Span))!;
            await rig.Ngn.ProgressAsync(ngnInvite, ngnAnswer, Ct);
            await using var talkie = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            Assert.IsTrue(talkie.ApplyAnswer(await rig.Ngn.EarlyUpdateAsync(ngnInvite, talkie.Offer(), Ct)));
            await rig.Ngn.AnswerAsync(ngnInvite, ngnAnswer, Ct);
            var answer = await phone.FinalAsync(outgoing, Ct);
            Assert.IsNull(answer.Headers.Get("Supported"));
            Assert.AreEqual(200, answer.StatusCode);
            Assert.IsTrue(callerMedia.ApplyAnswer(Encoding.UTF8.GetString(answer.Body.Span)));
            await phone.AckAsync(outgoing, answer, Ct);
            await BothWaysAsync(talkie.Rtp, callerMedia.Rtp);
            await phone.ByeAsync(outgoing, answer, Ct);
            await rig.Ngn.NextRequestAsync("BYE", Ct);
        }

        // 網がトーキの後にエラーで切ったら、その番号を内線へ返す (32 条の 5、[資料] 5.2)
        await using (var callerMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Phone, Ct), AudioCodecs.Preferred, secure: true) { Address = NgnNet.Phone.ToString() })
        {
            var outgoing = await phone.InviteAuthorizedAsync("0451234569", callerMedia.Offer(), Ct);
            var ngnInvite = await rig.Ngn.NextInviteAsync(Ct);
            await using var ngnSide = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            await rig.Ngn.ProgressAsync(ngnInvite, ngnSide.Answer(Encoding.UTF8.GetString(ngnInvite.Body.Span))!, Ct);
            await using var talkie = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            Assert.IsTrue(talkie.ApplyAnswer(await rig.Ngn.EarlyUpdateAsync(ngnInvite, talkie.Offer(), Ct)));
            await rig.Ngn.RejectAsync(ngnInvite, 503, Ct);
            Assert.AreEqual(503, (await phone.FinalAsync(outgoing, Ct)).StatusCode);
        }

        // 網へは無音でも RTP を送り続け、内線が保留にしたら保留音を送る (みなし保留)
        await using (var callerMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Phone, Ct), AudioCodecs.Preferred, secure: true) { Address = NgnNet.Phone.ToString() })
        await using (var probe = new RtpProbe())
        {
            var outgoing = await phone.InviteAuthorizedAsync("0451234568", callerMedia.Offer(), Ct);
            await rig.Ngn.AnswerAsync(await rig.Ngn.NextInviteAsync(Ct), probe.Answer, Ct);
            var answer = await phone.FinalAsync(outgoing, Ct);
            Assert.IsTrue(callerMedia.ApplyAnswer(Encoding.UTF8.GetString(answer.Body.Span)));
            await phone.AckAsync(outgoing, answer, Ct);
            // 内線は何も送らない。網へは無音が続く
            var talking = await probe.NextAsync(50, Ct);
            Assert.IsTrue(talking.All(p => p.Silent), "内線が黙っている間は無音");
            var number = SipBuild.CSeq(outgoing).Number;
            await phone.ReInviteAsync(outgoing, answer, callerMedia.Offer().Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal), ++number, Ct);
            // 保留音は 1 周 125 枚 (2.5 秒) なので、どこから数えても鳴る枚がある
            var held = await probe.NextAsync(125, Ct);
            Assert.IsGreaterThan(10, held.Count(p => !p.Silent), "保留の間は保留音");
            await phone.ReInviteAsync(outgoing, answer, callerMedia.Offer(), ++number, Ct);
            // 戻した後の数枚は、行き違いの保留音かもしれない
            var back = await probe.NextAsync(50, Ct);
            Assert.IsTrue(back.Skip(10).All(p => p.Silent), "保留を戻したら内線の音 (無音)");
            await phone.ByeAsync(outgoing, answer, Ct, ++number);
            await rig.Ngn.NextRequestAsync("BYE", Ct);
            probe.AssertContinuous();
        }

        // FAX を受ける: 内線が断り、留守電に出たところで送り手が CNG を出す
        var tiff = Path.Combine(rig.Dir, "in.tif");
        TestTiff.Write(tiff, pages: 1);
        await using (var media = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() })
        {
            // a=rtpmap の無い 0 と a=ptime の無い申し出 (答えにも書かない)
            var call = await rig.Ngn.InviteAsync("0312345670", NgnNumber, media.Offer().Replace("a=rtpmap:0 PCMU/8000\r\n", "").Replace("a=ptime:20\r\n", ""), Ct);
            await phone.RejectAsync(await phone.NextRequestAsync("INVITE", Ct), 486, Ct);
            var faxOk = await rig.Ngn.FinalAsync(call, Ct);
            Assert.IsTrue(media.ApplyAnswer(Encoding.UTF8.GetString(faxOk.Body.Span)));
            await rig.Ngn.AckAsync(call, faxOk, Ct);
            var sent = await FaxCall.RunAsync(media.Rtp, new FaxSessionFactory().Create(new FaxOptions(tiff, Sending: true)), Ct).WaitAsync(TimeSpan.FromSeconds(120), Ct);
            Assert.IsTrue(sent.Success, T30.Describe(sent.Code));
            await rig.Ngn.NextRequestAsync("BYE", Ct);
        }
        var fax = await rig.Base.OutcomeAsync(null, c => c.Number == "0312345670" && c.EndedAt is not null, Ct);
        Assert.AreEqual(Outcomes.Fax, fax.Outcome);

        // FAX を送る: 網へも同じ作法 (Route・timer・μ-law) で INVITE し、出た相手 (spandsp) へ送る
        var faxId = await rig.Host.App.Services.GetRequiredService<FaxSender>().AcceptAsync("0451234567", "%PDF-1.4\n"u8.ToArray(), Ct);
        var faxInvite = await rig.Ngn.NextInviteAsync(Ct);
        Assert.AreEqual($"sip:0451234567@{NgnDomain}", faxInvite.RequestUri);
        await using (var media = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() })
        {
            await rig.Ngn.AnswerAsync(faxInvite, media.Answer(Encoding.UTF8.GetString(faxInvite.Body.Span))!, Ct);
            var received = Path.Combine(rig.Dir, "out.tif");
            var result = await FaxCall.RunAsync(media.Rtp, new FaxSessionFactory().Create(new FaxOptions(received, Sending: false)), Ct).WaitAsync(TimeSpan.FromSeconds(120), Ct);
            Assert.IsTrue(result.Success, T30.Describe(result.Code));
        }
        Assert.AreEqual(Outcomes.FaxSent, (await rig.Base.OutcomeAsync(faxId, c => c.Outcome != Outcomes.FaxSending, Ct)).Outcome);
        await rig.Ngn.NextRequestAsync("BYE", Ct);

        // 最後に 186 を付けた 110 (この後の着信は呼び返しとして留守電に回さない)。網へは 110 で Privacy: none、時刻を残す
        await using (var callerMedia = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Phone, Ct), AudioCodecs.Preferred, secure: true) { Address = NgnNet.Phone.ToString() })
        {
            var outgoing = await phone.InviteAsync("186110", callerMedia.Offer(), Ct);
            var ngnInvite = await rig.Ngn.NextInviteAsync(Ct, privacy: "none");
            Assert.AreEqual($"sip:110@{NgnDomain}", ngnInvite.RequestUri);
            Assert.IsTrue(rig.Host.App.Services.GetRequiredService<EmergencyLog>().Recent());
            await using var ngnSide = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            await rig.Ngn.AnswerAsync(ngnInvite, ngnSide.Answer(Encoding.UTF8.GetString(ngnInvite.Body.Span))!, Ct);
            var answer = await phone.FinalAsync(outgoing, Ct);
            await phone.AckAsync(outgoing, answer, Ct);
            // 緊急通報の後の着信は、話し中でも断らずに鳴らす (呼び返しかもしれない)
            await using var callback = new MediaLeg(await rig.Ngn.Rtp.OpenAsync(NgnNet.Hgw, Ct), [UlawCodec.Codec], secure: false) { Address = NgnNet.Hgw.ToString() };
            await rig.Ngn.InviteAsync("110", NgnNumber, callback.Offer(), Ct);
            await phone.RejectAsync(await phone.NextRequestAsync("INVITE", Ct), 486, Ct);
            await phone.ByeAsync(outgoing, answer, Ct);
            await rig.Ngn.NextRequestAsync("BYE", Ct);
        }

        Assert.IsGreaterThan(1, rig.Ngn.Registrations, "網が指した期限で登録し直していない");
        lock (rig.Ngn.Problems) Assert.IsEmpty(rig.Ngn.Problems, string.Join("\n", rig.Ngn.Problems));
    }

    /// <summary>網の側の RTP を生のまま受ける (127.0.5.2:20140)。送り続けているか (seq に抜けが無く、間が空かない) と、無音かを見る</summary>
    sealed class RtpProbe : IAsyncDisposable
    {
        const int Port = 20140;
        readonly UdpClient udp = new(new IPEndPoint(NgnNet.Hgw, Port));
        readonly List<(long At, ushort Seq, bool Silent)> packets = [];
        readonly CancellationTokenSource stop = new();
        readonly Task loop;

        public RtpProbe() => loop = Task.Run(LoopAsync);

        /// <summary>このポートへ μ-law で答える SDP</summary>
        public string Answer => $"v=0\r\no=- 2 1 IN IP4 {NgnNet.Hgw}\r\ns=-\r\nc=IN IP4 {NgnNet.Hgw}\r\nt=0 0\r\nm=audio {Port} RTP/AVP 0 101\r\n"
            + "a=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\na=ptime:20\r\na=sendrecv\r\n";

        async Task LoopAsync()
        {
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(stop.Token);
                    var b = r.Buffer;
                    // μ-law (0) だけ数える。頭は 12 バイト (koukan は CSRC も拡張も付けない)
                    if (b.Length <= 12 || (b[1] & 0x7f) != 0) continue;
                    var silent = b.AsSpan(12).IndexOfAnyExcept(Ulaw.Silence) < 0;
                    lock (packets) packets.Add((System.Diagnostics.Stopwatch.GetTimestamp(), System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)), silent));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>これから届く <paramref name="count"/> 枚</summary>
        public async Task<List<(long At, ushort Seq, bool Silent)>> NextAsync(int count, CancellationToken ct)
        {
            int start;
            lock (packets) start = packets.Count;
            for (var i = 0; i < 400; i++)
            {
                lock (packets)
                    if (packets.Count >= start + count) return packets.GetRange(start, count);
                await Task.Delay(25, ct);
            }
            throw new AssertFailedException("網へ RTP が届きませんでした");
        }

        /// <summary>出てから切るまで、seq に抜けが無く、実時間で 1 秒 (時計を速めているので 5 秒) より空かない (並べて走らせても揺れない長さ)</summary>
        public void AssertContinuous()
        {
            lock (packets)
                for (var i = 1; i < packets.Count; i++)
                {
                    Assert.AreEqual((ushort)(packets[i - 1].Seq + 1), packets[i].Seq, $"{i} 枚目の前に抜けがある");
                    Assert.IsLessThan(TimeSpan.FromSeconds(1), System.Diagnostics.Stopwatch.GetElapsedTime(packets[i - 1].At, packets[i].At), $"{i} 枚目の前が空いた");
                }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await loop;
            udp.Dispose();
            stop.Dispose();
        }
    }

    /// <summary>
    /// 偽の網 (ひかり電話の SIP サーバ)。認証は問わない。koukan から来るものに、網の作法 ([UNI] 別表 1) を確かめる:
    /// rport を付けない、Allow に OPTIONS を書かず 1xx にも書く、REGISTER は From と To が同じで Supported: path、網が指した期限で登録し直す、
    /// INVITE は Service-Route を Route に入れ timer と Session-Expires と P-Preferred-Identity を書く、SDP は PCMU だけで a=ptime がある、答えの a= は申し出のもの
    /// </summary>
    sealed class FakeNgn : IAsyncDisposable
    {
        const string ServiceRoute = "<sip:sr.ngn.test;lr>";
        readonly UdpSipTransport transport = new(new IPEndPoint(NgnNet.Hgw, 5060));
        readonly List<SipMessage> inbox = [];
        readonly CancellationTokenSource stop = new();
        readonly Task loop;
        static readonly SipPeer Koukan = new(SipTransportKind.Udp, new IPEndPoint(NgnLocal, 5060));

        /// <summary>網が指す登録の期限 (秒)。短くして、通しの間に登録し直させる</summary>
        const int Granted = 6;
        int registered;
        long? lastRegister;

        /// <summary>作法から外れたもの</summary>
        public List<string> Problems { get; } = [];

        public RtpSessionFactory Rtp { get; } = new(20100, 20139, time: Clock);

        public FakeNgn() => loop = Task.Run(LoopAsync);

        async Task LoopAsync()
        {
            try
            {
                await foreach (var r in transport.Received.ReadAllAsync(stop.Token))
                {
                    var m = r.Message;
                    try
                    {
                        if (m.IsRequest) Assert.DoesNotContain(";rport", m.Headers.Get("Via")!, "網へは rport を付けない");
                        Assert.DoesNotContain("OPTIONS", m.Headers.Get("Allow") ?? "", "Allow に規定外のメソッドを書かない");
                        if (!m.IsRequest && m.StatusCode is > 100 and < 200) Assert.Contains("UPDATE", m.Headers.Get("Allow") ?? "", "1xx に Allow を書く");
                        if (m.Method == "REGISTER")
                        {
                            Assert.AreEqual($"sip:{NgnDomain}", m.RequestUri);
                            Assert.AreEqual(Uri(m, "From"), Uri(m, "To"));
                            Assert.AreEqual($"sip:{NgnNumber}@{NgnDomain}", Uri(m, "To"));
                            Assert.AreEqual("path", m.Headers.Get("Supported"));
                            Assert.Contains("UPDATE", m.Headers.Get("Allow") ?? "");
                            Assert.DoesNotContain(";q=", m.Headers.Get("Contact")!);
                            Assert.DoesNotContain("transport=", m.Headers.Get("Contact")!);
                            // 2 度目からは、網が指した期限を求め、切れる前に送り直す
                            var expires = m.Headers.Get("Expires") ?? "";
                            if (lastRegister is { } at && expires != "0")
                            {
                                Assert.AreEqual(Granted.ToString(System.Globalization.CultureInfo.InvariantCulture), expires, "網が指した期限を求める");
                                Assert.IsLessThan(TimeSpan.FromSeconds(Granted), System.Diagnostics.Stopwatch.GetElapsedTime(at), "期限の前に登録し直す");
                            }
                        }
                    }
                    catch (AssertFailedException ex)
                    {
                        // 受ける輪の中では投げずに残し、テストの終わりに落とす
                        lock (Problems) Problems.Add(ex.Message);
                    }
                    if (m.Method == "REGISTER")
                    {
                        var res = SipBuild.Response(m, 200);
                        res.Headers.Add("Contact", $"{m.Headers.Get("Contact")};expires={Granted}");
                        res.Headers.Add("Service-Route", ServiceRoute);
                        res.Headers.Add("P-Associated-URI", $"<tel:+81{NgnNumber[1..]}>");
                        lastRegister = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (m.Headers.Get("Expires") != "0") Interlocked.Increment(ref registered);
                        await transport.SendAsync(res, Koukan, stop.Token);
                        continue;
                    }
                    lock (inbox) inbox.Add(m);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        static string Uri(SipMessage m, string header) => SipSyntax.ParseNameAddr(m.Headers.Get(header)!)!.Uri;

        /// <summary>網への登録 (期限 0 を除く) の回数</summary>
        public int Registrations => Volatile.Read(ref registered);

        public async Task RegisteredAsync(CancellationToken ct)
        {
            for (var i = 0; i < 200 && Volatile.Read(ref registered) == 0; i++) await Task.Delay(25, ct);
            Assert.AreNotEqual(0, Volatile.Read(ref registered), "網に登録されませんでした");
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
            throw new AssertFailedException("網に届きませんでした");
        }

        public Task<SipMessage> NextRequestAsync(string method, CancellationToken ct) => TakeAsync(m => m.Method == method, ct);

        Task SendAsync(SipMessage m, CancellationToken ct) => transport.SendAsync(m, Koukan, ct).AsTask();

        /// <summary>koukan からの INVITE。作法を確かめて返す。Privacy は 184 なら id、186 なら none、どちらも無ければ付けない</summary>
        public async Task<SipMessage> NextInviteAsync(CancellationToken ct, string? privacy = null)
        {
            var m = await NextRequestAsync("INVITE", ct);
            Assert.AreEqual(ServiceRoute, m.Headers.Get("Route"));
            Assert.AreEqual($"sip:{NgnNumber}@{NgnDomain}", Uri(m, "From"));
            Assert.AreEqual($"<sip:{NgnNumber}@{NgnDomain}>", m.Headers.Get("P-Preferred-Identity"));
            Assert.AreEqual(privacy, m.Headers.Get("Privacy"));
            Assert.Contains("timer", m.Headers.Get("Supported")!);
            Assert.Contains("100rel", m.Headers.Get("Supported")!);
            Assert.Contains("PRACK", m.Headers.Get("Allow")!);
            Assert.Contains("UPDATE", m.Headers.Get("Allow")!);
            Assert.IsNotNull(m.Headers.Get("Session-Expires"));
            var sdp = Encoding.UTF8.GetString(m.Body.Span);
            Assert.Contains(" RTP/AVP 0 101\r\n", sdp, "網へは μ-law と telephone-event だけ");
            Assert.Contains("a=ptime:20", sdp);
            Assert.Contains("c=IN IP4 127.0.5.4\r\n", sdp, "網へは網の側の住所を見せる");
            Assert.Contains("127.0.5.4", m.Headers.Get("Contact")!);
            return m;
        }

        /// <summary>koukan からの INVITE に 200 で出る (ACK を待つ)。BYE には 200 を返す</summary>
        public async Task AnswerAsync(SipMessage invite, string sdp, CancellationToken ct)
        {
            var ok = SipBuild.Response(invite, 200, "ngn-answer");
            ok.Headers.Add("Contact", "<sip:127.0.5.2:5060>");
            ok.Headers.Add("Require", "timer");
            ok.Headers.Add("Session-Expires", "1800;refresher=uac");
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

        /// <summary>信頼できる 183 (RSeq 1) と答えの SDP を送り、PRACK を確かめて 200 を返す (付表 ii-6 の 3・4)</summary>
        public async Task ProgressAsync(SipMessage invite, string sdp, CancellationToken ct)
        {
            var progress = SipBuild.Response(invite, 183, "ngn-answer");
            progress.Headers.Add("Contact", "<sip:127.0.5.2:5060>");
            progress.Headers.Add("Require", "100rel");
            progress.Headers.Add("RSeq", "1");
            progress.Headers.Add("Content-Type", "application/sdp");
            progress.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(progress, ct);
            var prack = await NextRequestAsync("PRACK", ct);
            Assert.AreEqual("sip:127.0.5.2:5060", prack.RequestUri);
            Assert.AreEqual($"1 {SipBuild.CSeq(invite).Number} INVITE", prack.Headers.Get("RAck"));
            Assert.AreEqual(progress.Headers.Get("To"), prack.Headers.Get("To"));
            await SendAsync(SipBuild.Response(prack, 200), ct);
        }

        /// <summary>出る前の UPDATE で網のトーキの SDP を申し出る。koukan の答えを返す</summary>
        public async Task<string> EarlyUpdateAsync(SipMessage invite, string sdp, CancellationToken ct)
        {
            var m = new SipMessage { Method = "UPDATE", RequestUri = SipSyntax.ParseNameAddr(invite.Headers.Get("Contact")!)!.Uri };
            m.Headers.Add("Via", $"SIP/2.0/UDP 127.0.5.2:5060;branch={SipBuild.NewBranch()}");
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", $"{invite.Headers.Get("To")};tag=ngn-answer");
            m.Headers.Add("To", invite.Headers.Get("From")!);
            m.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
            m.Headers.Add("CSeq", "1 UPDATE");
            m.Headers.Add("Supported", "timer");
            m.Headers.Add("Contact", "<sip:127.0.5.2:5060>");
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
            await SendAsync(m, ct);
            var ok = await TakeAsync(r => !r.IsRequest && r.Headers.Get("Call-ID") == m.Headers.Get("Call-ID") && SipBuild.CSeq(r).Method == "UPDATE", ct);
            Assert.AreEqual(200, ok.StatusCode);
            Assert.AreEqual("timer", ok.Headers.Get("Supported"));
            Assert.AreEqual("timer", ok.Headers.Get("Require"));
            SameAsOffer(sdp, Encoding.UTF8.GetString(ok.Body.Span));
            return Encoding.UTF8.GetString(ok.Body.Span);
        }

        /// <summary>koukan からの INVITE を断る (ACK を受ける)</summary>
        public async Task RejectAsync(SipMessage invite, int code, CancellationToken ct)
        {
            await SendAsync(SipBuild.Response(invite, code, "ngn-answer"), ct);
            await NextRequestAsync("ACK", ct);
        }

        /// <summary>koukan へ着信を作る。Request-URI は登録の Contact、To は番号。番号は P-Asserted-Identity で渡す</summary>
        public async Task<SipMessage> InviteAsync(string from, string to, string sdp, CancellationToken ct, int port = 5060)
        {
            var m = new SipMessage { Method = "INVITE", RequestUri = $"sip:{to}@127.0.5.4:{port}" };
            m.Headers.Add("Via", $"SIP/2.0/UDP 127.0.5.2:5060;branch={SipBuild.NewBranch()}");
            m.Headers.Add("Max-Forwards", "70");
            m.Headers.Add("From", $"<sip:{from}@{NgnDomain}>;tag={SipBuild.NewTag()}");
            m.Headers.Add("To", $"<sip:{to}@{NgnDomain}>");
            m.Headers.Add("P-Asserted-Identity", $"<tel:{from}>");
            m.Headers.Add("Contact", "<sip:127.0.5.2:5060>");
            m.Headers.Add("Call-ID", SipBuild.NewCallId());
            m.Headers.Add("CSeq", "1 INVITE");
            m.Headers.Add("Supported", "timer, 100rel");
            m.Headers.Add("Session-Expires", "1800");
            m.Headers.Add("Content-Type", "application/sdp");
            // telephone-event は 100 にする (答えのペイロード型が申し出のままかを見る)
            m.Body = Encoding.UTF8.GetBytes(sdp.Replace(" 0 101\r\n", " 0 100\r\n").Replace(":101 ", ":100 "));
            await SendAsync(m, ct);
            return m;
        }

        /// <summary>koukan の最終の応答。2xx の答えは、ペイロード型と a= の値が申し出と同じかを見る (付表 ii-4 の 6・7)</summary>
        public async Task<SipMessage> FinalAsync(SipMessage invite, CancellationToken ct)
        {
            var m = await TakeAsync(m => !m.IsRequest && m.StatusCode >= 200 && m.Headers.Get("Call-ID") == invite.Headers.Get("Call-ID"), ct);
            if (m.StatusCode >= 300) return m;
            SameAsOffer(Encoding.UTF8.GetString(invite.Body.Span), Encoding.UTF8.GetString(m.Body.Span));
            Assert.AreEqual("timer", m.Headers.Get("Supported"));
            return m;
        }

        /// <summary>答えの a= 行 (向きは逆にするので除く) が全部申し出にある</summary>
        void SameAsOffer(string offer, string answer)
        {
            var offered = offer.Split("\r\n");
            foreach (var line in answer.Split("\r\n").Where(l => l.StartsWith("a=", StringComparison.Ordinal) && l is not ("a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive")))
                if (!offered.Contains(line)) lock (Problems) Problems.Add($"答えの {line} が申し出に無い");
        }

        public Task AckAsync(SipMessage invite, SipMessage ok, CancellationToken ct) => SendAsync(InDialog(invite, ok, "ACK", 1), ct);

        public async Task ByeAsync(SipMessage invite, SipMessage ok, CancellationToken ct)
        {
            var bye = InDialog(invite, ok, "BYE", 2);
            await SendAsync(bye, ct);
            await TakeAsync(m => !m.IsRequest && m.Headers.Get("Call-ID") == bye.Headers.Get("Call-ID") && SipBuild.CSeq(m).Method == "BYE", ct);
        }

        static SipMessage InDialog(SipMessage invite, SipMessage ok, string method, uint cseq)
        {
            var m = new SipMessage { Method = method, RequestUri = SipSyntax.ParseNameAddr(ok.Headers.Get("Contact")!)!.Uri };
            m.Headers.Add("Via", $"SIP/2.0/UDP 127.0.5.2:5060;branch={SipBuild.NewBranch()}");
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
}
