using System.Net;
using System.Security.Cryptography.X509Certificates;
using Koukan.Phones;
using Koukan.Sdp;
using Koukan.Sip;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>内線と Asterisk の間の通話 (B2BUA)。SIP と RTP は偽物</summary>
[TestClass]
public sealed class PhoneSwitchTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    static readonly SipPeer Asterisk = new(SipTransportKind.Udp, new IPEndPoint(IPAddress.Loopback, 5060));

    /// <summary>Asterisk の申し出 (μ-law と telephone-event)</summary>
    const string AsteriskOffer = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Asterisk\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\n" +
        "m=audio 20000 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-16\r\na=ptime:20\r\na=sendrecv\r\n";

    /// <summary>鍵と塩の 30 バイト (テストの値)</summary>
    const string PhoneKey = "YUJDZGVmZ2hpSktMbW5vcFFSU3R1dnd4eXpBQkNE";

    /// <summary>Groundwire のような申し出 (SRTP・Opus と μ-law)</summary>
    static string PhoneOffer(string protocol = "RTP/SAVP") => "v=0\r\no=- 5 1 IN IP4 198.51.100.7\r\ns=Groundwire\r\nc=IN IP4 198.51.100.7\r\nt=0 0\r\n" +
        $"m=audio 4000 {protocol} 106 0 101\r\na=rtpmap:106 opus/48000/2\r\na=fmtp:106 useinbandfec=1\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/48000\r\n" +
        $"a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:{PhoneKey}\r\na=sendrecv\r\n";

    sealed class Rig : IAsyncDisposable
    {
        public FakeUserAgent Ua { get; } = new();
        public FakeRegistrar Registrar { get; } = new();
        public FakeRtpFactory Rtp { get; } = new();
        public PhoneSwitch Switch { get; }

        public Rig()
        {
            var config = new PhoneConfig(["201", "202"], IPAddress.Parse("192.168.1.5"), IPAddress.Parse("203.0.113.10"), "secrets", (10000, 10039));
            Switch = new PhoneSwitch(Ua, Registrar, Rtp, config, NullLogger<PhoneSwitch>.Instance);
        }

        public Task StartAsync(CancellationToken ct) => Switch.StartAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await Switch.StopAsync(CancellationToken.None);
            Switch.Dispose();
        }

        public FakeRtp Opened(IPAddress local) => Rtp.Opened.Single(r => r.LocalEndPoint.Address.Equals(local));
    }

    static SipContact Contact(string ext, string host) =>
        new(ext, $"sip:{ext}@{host}:5061;transport=tls", new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse(host), 5061), host), DateTimeOffset.UtcNow.AddMinutes(10));

    /// <summary>こちらの申し出に、内線が Opus と自分の鍵で答える</summary>
    static string PhoneAnswer(string offer)
    {
        var o = SessionDescription.Parse(offer);
        var opus = o.Media[0].Formats.First(f => f.Name == "opus");
        var te = o.Media[0].Formats.First(f => f.Name == "telephone-event" && f.ClockRate == 48000);
        return "v=0\r\no=- 9 1 IN IP4 198.51.100.7\r\ns=-\r\nc=IN IP4 198.51.100.7\r\nt=0 0\r\n" +
            $"m=audio 4002 RTP/SAVP {opus.PayloadType} {te.PayloadType}\r\na=rtpmap:{opus.PayloadType} opus/48000/2\r\na=rtpmap:{te.PayloadType} telephone-event/48000\r\n" +
            $"a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:{PhoneKey}\r\na=sendrecv\r\n";
    }

    [TestMethod]
    public async Task Asteriskからの着信を登録先を全部呼んで最初に出たものとつなぐ()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);

        var (outside, outsideDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        var (inside, insideDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("0312345678", outside.FromUser);
        // 外 (SIPIS) へは外から見た住所、LAN の中へは LAN の住所を見せる。どちらも SRTP
        var offer = SessionDescription.Parse(outside.Sdp);
        Assert.AreEqual("203.0.113.10", offer.Media[0].Address ?? offer.Address);
        Assert.AreEqual("RTP/SAVP", offer.Media[0].Protocol);
        Assert.AreEqual("opus", offer.Media[0].Formats[0].Name);
        Assert.IsNotNull(offer.Media[0].Crypto);
        var insideOffer = SessionDescription.Parse(inside.Sdp);
        Assert.AreEqual("192.168.1.5", insideOffer.Media[0].Address ?? insideOffer.Address);

        insideDialog.Raise(new SipProvisional(180, null));
        Assert.AreEqual("ring", (await trunk.NextAsync(Ct)).Action);
        outsideDialog.Raise(new SipAnswered(PhoneAnswer(outside.Sdp)));
        Assert.AreEqual("hangup", (await insideDialog.NextAsync(Ct)).Action);
        var (action, answer) = await trunk.NextAsync(Ct);
        Assert.AreEqual("accept", action);
        var a = SessionDescription.Parse(answer!);
        Assert.AreEqual("PCMU", a.Media[0].Formats[0].Name);
        Assert.AreEqual("127.0.0.1", a.Media[0].Address ?? a.Address);

        // 両側の RTP が設定され、音が渡る
        var trunkRtp = rig.Opened(IPAddress.Loopback);
        var phoneRtp = rig.Opened(IPAddress.Any);
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 20000), trunkRtp.Parameters!.Remote);
        Assert.AreEqual(0, trunkRtp.Parameters.PayloadType);
        Assert.AreEqual(101, trunkRtp.Parameters.DtmfPayloadType);
        Assert.IsNull(trunkRtp.Parameters.SendKey);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4002), phoneRtp.Parameters!.Remote);
        Assert.AreEqual("opus", phoneRtp.Parameters.Codec.Info.Name);
        Assert.IsNotNull(phoneRtp.Parameters.ReceiveKey);
        Assert.AreSequenceEqual(Convert.FromBase64String(offer.Media[0].Crypto![0].KeyParams)[..16], phoneRtp.Parameters.SendKey!.MasterKey);
        Assert.AreEqual(phoneRtp.Level, await trunkRtp.Sent.Reader.ReadAsync(Ct));
        Assert.AreEqual(trunkRtp.Level, await phoneRtp.Sent.Reader.ReadAsync(Ct));
        // DTMF も渡す
        phoneRtp.DtmfIn.Writer.TryWrite(new('5', TimeSpan.FromMilliseconds(100)));
        Assert.AreEqual('5', await trunkRtp.DtmfSent.Reader.ReadAsync(Ct));

        // 保留 (re-INVITE) の答えには、出た相手 (外) に見せた住所を書く
        outsideDialog.Raise(new SipReoffered(PhoneOffer().Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal)));
        var (reanswer, resdp) = await outsideDialog.NextAsync(Ct);
        Assert.AreEqual("reanswer", reanswer);
        var re = SessionDescription.Parse(resdp!);
        Assert.AreEqual("203.0.113.10", re.Media[0].Address ?? re.Address);

        // Asterisk が切ったら内線も切る
        trunk.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await outsideDialog.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 二つの登録先がほぼ同時に出たら片方を切る()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (first, firstDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        var (second, secondDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        // 切る前に、どちらの答えも届いている
        firstDialog.Raise(new SipAnswered(PhoneAnswer(first.Sdp)));
        secondDialog.Raise(new SipAnswered(PhoneAnswer(second.Sdp)));
        Assert.AreEqual("accept", (await trunk.NextAsync(Ct)).Action);
        // 出た相手が決まったら、ほかは全部切る (出ていれば UA が BYE を送る)
        var hung = await Task.WhenAny(firstDialog.NextAsync(Ct), secondDialog.NextAsync(Ct));
        Assert.AreEqual("hangup", (await hung).Action);
    }

    [TestMethod]
    public async Task 止めるときはつながった通話の両側を切る()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        phone.Raise(new SipAnswered(PhoneAnswer(invite.Sdp)));
        Assert.AreEqual("accept", (await trunk.NextAsync(Ct)).Action);

        var stop = rig.Switch.StopAsync(Ct);
        Assert.AreEqual("hangup", (await trunk.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
        // 切った相手の終わりを受けて、待たずに止まる
        await stop.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "音を渡せなくなった")]
    [DataRow(true, DisplayName = "200 を送れなかった")]
    public async Task 通話の途中で失敗したら両側を切る(bool acceptFails)
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer) { AcceptFails = acceptFails };
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        phone.Raise(new SipAnswered(PhoneAnswer(invite.Sdp)));
        Assert.AreEqual("accept", (await trunk.NextAsync(Ct)).Action);
        if (!acceptFails) rig.Opened(IPAddress.Any).ReadFails = true;
        Assert.AreEqual("hangup", (await trunk.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 登録が無ければ480()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "202", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        Assert.AreEqual("reject 480", (await trunk.NextAsync(Ct)).Action);
        var unknown = new FakeDialog(Asterisk, "0312345678", "299", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(unknown, Ct);
        Assert.AreEqual("reject 404", (await unknown.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 全部の登録先が断ったら話し中を返す()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (_, first) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        var (_, second) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        first.Raise(new SipEnded(SipEndReason.Rejected, 480));
        second.Raise(new SipEnded(SipEndReason.Rejected, 486));
        Assert.AreEqual("reject 486", (await trunk.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task つながりの切れた登録先は飛ばし全部だめなら480でポートが尽きたら503()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        rig.Ua.Unreachable.Add(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 5061));
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (invite, _) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("sip:201@192.168.1.20:5061;transport=tls", invite.RequestUri);

        rig.Ua.Unreachable.Add(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 5061));
        var again = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(again, Ct);
        Assert.AreEqual("reject 480", (await again.NextAsync(Ct)).Action);

        // RTP のポートが尽きたら 503 (487 は CANCEL への応答なので使わない)
        rig.Rtp.Exhausted = true;
        var full = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(full, Ct);
        Assert.AreEqual("reject 503", (await full.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task Asteriskが呼び出しを止めたら内線へのINVITEも止める()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        trunk.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 内線からの発信をAsteriskへ出す()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);

        var (invite, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("sip:0312345678@127.0.0.1:5060", invite.RequestUri);
        Assert.AreEqual(Asterisk, invite.To);
        Assert.AreEqual("201", invite.FromUser);
        var offer = SessionDescription.Parse(invite.Sdp);
        Assert.AreEqual("RTP/AVP", offer.Media[0].Protocol);
        Assert.AreEqual("PCMU", offer.Media[0].Formats[0].Name);

        // 早期のメディア (183 と SDP) は内線にも 183 と答えで返し、出る前から音を渡す
        trunk.Raise(new SipProvisional(183, AsteriskOffer));
        var (progress, early) = await phone.NextAsync(Ct);
        Assert.AreEqual("progress", progress);
        var trunkRtp = rig.Opened(IPAddress.Loopback);
        Assert.AreEqual(trunkRtp.Level, await rig.Opened(IPAddress.Any).Sent.Reader.ReadAsync(Ct));
        trunk.Raise(new SipAnswered(AsteriskOffer));
        var (action, answer) = await phone.NextAsync(Ct);
        Assert.AreEqual("accept", action);
        Assert.AreEqual(early, answer);
        var a = SessionDescription.Parse(answer!);
        Assert.AreEqual("opus", a.Media[0].Formats[0].Name);
        Assert.AreEqual(106, a.Media[0].Formats[0].PayloadType);
        Assert.AreEqual("203.0.113.10", a.Media[0].Address ?? a.Address);
        Assert.AreEqual(1, a.Media[0].Crypto![0].Tag);
        Assert.AreNotEqual(PhoneKey, a.Media[0].Crypto![0].KeyParams);
        var phoneRtp = rig.Opened(IPAddress.Any);
        Assert.AreSequenceEqual(Convert.FromBase64String(PhoneKey)[..16], phoneRtp.Parameters!.ReceiveKey!.MasterKey);
        Assert.AreEqual(101, phoneRtp.Parameters.DtmfPayloadType);
        // 送るのはこちらの答えの鍵
        Assert.AreSequenceEqual(Convert.FromBase64String(a.Media[0].Crypto![0].KeyParams)[..16], phoneRtp.Parameters.SendKey!.MasterKey);

        // 内線が保留 (re-INVITE) にしても答える
        phone.Raise(new SipReoffered(PhoneOffer().Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal)));
        var (reanswer, sdp) = await phone.NextAsync(Ct);
        Assert.AreEqual("reanswer", reanswer);
        Assert.AreEqual(MediaDirection.RecvOnly, SessionDescription.Parse(sdp!).Media[0].Direction);
        // 保留の間は内線へ送らない
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.RecvOnly, phoneRtp.Parameters!.Direction);

        // 合わない re-INVITE (SRTP でない) は 488 で断り、通話は続ける
        phone.Raise(new SipReoffered(PhoneOffer("RTP/AVP")));
        Assert.AreEqual("rejectreoffer 488", (await phone.NextAsync(Ct)).Action);

        // 取り消された re-INVITE (住所の変わり) は、前の送り先に戻して続ける
        phone.ReofferCancelled = true;
        phone.Raise(new SipReoffered(PhoneOffer().Replace("m=audio 4000", "m=audio 4100", StringComparison.Ordinal)));
        Assert.AreEqual("reanswer", (await phone.NextAsync(Ct)).Action);
        var before = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4000);
        for (var i = 0; i < 50 && !before.Equals(phoneRtp.Parameters!.Remote); i++) await Task.Delay(20, Ct);
        Assert.AreEqual(before, phoneRtp.Parameters!.Remote);

        phone.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await trunk.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 早期のメディアの後に断られたら内線にも断る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        trunk.Raise(new SipProvisional(183, AsteriskOffer));
        Assert.AreEqual("progress", (await phone.NextAsync(Ct)).Action);
        // 早期のメディアの後の 180 は返さない (呼び出し音に替えて案内を止める電話機がある)
        trunk.Raise(new SipProvisional(180, null));
        trunk.Raise(new SipEnded(SipEndReason.Rejected, 486));
        Assert.AreEqual("reject 486", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 早期のメディアの途中で音を渡せなくなったら503で断り相手を切る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        trunk.Raise(new SipProvisional(183, AsteriskOffer));
        Assert.AreEqual("progress", (await phone.NextAsync(Ct)).Action);
        rig.Opened(IPAddress.Loopback).ReadFails = true;
        Assert.AreEqual("reject 503", (await phone.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await trunk.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 同時に鳴らす登録先の早期のメディアは使わない()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var trunk = new FakeDialog(Asterisk, "0312345678", "201", AsteriskOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(trunk, Ct);
        var (first, firstDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        await rig.Ua.Invites.Reader.ReadAsync(Ct);
        firstDialog.Raise(new SipProvisional(183, PhoneAnswer(first.Sdp)));
        Assert.AreEqual("ring", (await trunk.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 答えの向きは逆にし古い書き方の保留では送り先を変えず送らない()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        // Asterisk が recvonly で答えたら、こちらは送るだけ
        trunk.Raise(new SipAnswered(AsteriskOffer.Replace("a=sendrecv", "a=recvonly", StringComparison.Ordinal)));
        Assert.AreEqual("accept", (await phone.NextAsync(Ct)).Action);
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.SendOnly, rig.Opened(IPAddress.Loopback).Parameters!.Direction);

        phone.Raise(new SipReoffered(PhoneOffer().Replace("c=IN IP4 198.51.100.7", "c=IN IP4 0.0.0.0", StringComparison.Ordinal)));
        Assert.AreEqual("reanswer", (await phone.NextAsync(Ct)).Action);
        var phoneRtp = rig.Opened(IPAddress.Any);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4000), phoneRtp.Parameters!.Remote);
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.RecvOnly, phoneRtp.Parameters.Direction);
    }

    [TestMethod]
    public async Task Opusでも8000のtelephone_eventでDTMFを受ける()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var offer = PhoneOffer().Replace("telephone-event/48000", "telephone-event/8000", StringComparison.Ordinal);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", offer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        trunk.Raise(new SipAnswered(AsteriskOffer));
        Assert.AreEqual("accept", (await phone.NextAsync(Ct)).Action);
        var p = rig.Opened(IPAddress.Any).Parameters!;
        Assert.AreEqual("opus", p.Codec.Info.Name);
        Assert.AreEqual(101, p.DtmfPayloadType);
        Assert.AreEqual(8000, p.DtmfClockRate);
    }

    [TestMethod]
    public async Task 内線のSRTPでない呼びは488()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000), "c1"), "201", "0312345678", PhoneOffer("RTP/AVP"));
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        Assert.AreEqual("reject 488", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task Asteriskが断ったら内線にも断る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("192.168.1.20"), 40000), "c1"), "201", "0101234567", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (invite, trunk) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("sip:0101234567@127.0.0.1:5060", invite.RequestUri);
        trunk.Raise(new SipEnded(SipEndReason.Rejected, 404));
        Assert.AreEqual("reject 404", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 数字でない宛先はAsteriskへ送らずに断る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = new FakeDialog(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse("192.168.1.20"), 40000), "c1"), "201", "*31#0101234567", PhoneOffer());
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        Assert.AreEqual("reject 404", (await phone.NextAsync(Ct)).Action);
    }
}

[TestClass]
public sealed class SrtpTests
{
    [TestMethod]
    public void 鍵をacryptoと行き来できる()
    {
        var key = Srtp.NewKey();
        var crypto = Srtp.ToCrypto(3, key);
        Assert.AreEqual(Srtp.Suite80, crypto.Suite);
        var back = Srtp.FromCrypto(crypto)!;
        Assert.AreSequenceEqual(key.MasterKey, back.MasterKey);
        Assert.AreSequenceEqual(key.MasterSalt, back.MasterSalt);
        Assert.IsNull(Srtp.FromCrypto(crypto with { Suite = "F8_128_HMAC_SHA1_80" }));
        Assert.IsNull(Srtp.FromCrypto(crypto with { Suite = "AES_CM_128_HMAC_SHA1_32" }));
        Assert.IsNull(Srtp.FromCrypto(crypto with { KeyParams = crypto.KeyParams + "|2^20|1:4" }));
        // 寿命は、1 つの通話で尽きない長さ (2^31 以上) なら読み捨てる
        Assert.IsNull(Srtp.FromCrypto(crypto with { KeyParams = crypto.KeyParams + "|2^20" }));
        Assert.AreSequenceEqual(key.MasterKey, Srtp.FromCrypto(crypto with { KeyParams = crypto.KeyParams + "|2^31" })!.MasterKey);
        Assert.AreSequenceEqual(key.MasterKey, Srtp.FromCrypto(crypto with { KeyParams = crypto.KeyParams + "|2147483648" })!.MasterKey);
        Assert.IsNull(Srtp.FromCrypto(crypto with { KeyParams = "c2hvcnQ=" }));
    }
}

[TestClass]
public sealed class PhoneCredentialsTests
{
    [TestMethod]
    public void パスワードとクライアント証明書の内線()
    {
        using var temp = new Temp();
        Directory.CreateDirectory(temp.Path("sip"));
        File.WriteAllText(temp.Path("sip/password-201"), "long-random\n");
        File.WriteAllText(temp.Path("sip/password-202"), " ");
        var credentials = new PhoneCredentials(new PhoneConfig(["201", "202"], IPAddress.Loopback, null, temp.Path("sip"), (10000, 10039)));
        Assert.AreEqual("long-random", credentials.Password("201"));
        // 空・知らない内線・ファイルの無い内線は通さない
        Assert.IsNull(credentials.Password("202"));
        Assert.IsNull(credentials.Password("203"));
        Assert.IsNull(credentials.Password("../sip/password-201"));

        using var key = System.Security.Cryptography.ECDsa.Create();
        X509Certificate2 Cert(string cn) => new CertificateRequest($"CN={cn}", key, System.Security.Cryptography.HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        using var phone = Cert("201");
        using var tablet = Cert("201");
        using var removed = Cert("201");
        File.WriteAllText(temp.Path("sip/cert-201.crt"), phone.ExportCertificatePem() + "\n" + tablet.ExportCertificatePem());
        var withCerts = new PhoneCredentials(new PhoneConfig(["201", "202"], IPAddress.Loopback, null, temp.Path("sip"), (10000, 10039)));
        Assert.AreEqual("201", withCerts.ExtensionOf(phone));
        Assert.AreEqual("201", withCerts.ExtensionOf(tablet));
        // CN が同じでも、並べていない証明書 (外した端末) は通さない
        Assert.IsNull(withCerts.ExtensionOf(removed));
    }
}
