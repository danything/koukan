using System.Net;
using System.Security.Cryptography.X509Certificates;
using Koukan.Calls;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Phones;
using Koukan.Sdp;
using Koukan.Sip;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>内線と HGW の間の通話 (B2BUA)・留守電・FAX。SIP と RTP と FAX は偽物</summary>
[TestClass]
public sealed class PhoneSwitchTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    static readonly SipPeer Hgw = new(SipTransportKind.Udp, new IPEndPoint(IPAddress.Parse("192.168.1.1"), 5060));

    static readonly FastTime Fast = new(10);

    /// <summary>HGW の申し出 (μ-law と telephone-event)</summary>
    const string HgwOffer = "v=0\r\no=- 1 1 IN IP4 192.168.1.1\r\ns=-\r\nc=IN IP4 192.168.1.1\r\nt=0 0\r\n" +
        "m=audio 20000 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-16\r\na=ptime:20\r\na=sendrecv\r\n";

    /// <summary>鍵と塩の 30 バイト (テストの値)</summary>
    const string PhoneKey = "YUJDZGVmZ2hpSktMbW5vcFFSU3R1dnd4eXpBQkNE";

    /// <summary>Groundwire のような申し出 (SRTP・Opus と μ-law)</summary>
    static string PhoneOffer(string protocol = "RTP/SAVP") => "v=0\r\no=- 5 1 IN IP4 198.51.100.7\r\ns=Groundwire\r\nc=IN IP4 198.51.100.7\r\nt=0 0\r\n" +
        $"m=audio 4000 {protocol} 106 0 101\r\na=rtpmap:106 opus/48000/2\r\na=fmtp:106 useinbandfec=1\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/48000\r\n" +
        $"a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:{PhoneKey}\r\na=sendrecv\r\n";

    sealed class Rig : IAsyncDisposable
    {
        readonly Temp temp = new();
        public FakeUserAgent Ua { get; } = new();
        public FakeRegistrar Registrar { get; } = new();
        public FakeRtpFactory Rtp { get; }
        public FakeFaxFactory Faxes { get; } = new();
        public CallLog Log { get; }
        public EmergencyLog Emergencies { get; }
        public string Spool => temp.Path("spool");
        public PhoneSwitch Switch { get; }
        public List<Call> Completed { get; } = [];

        /// <param name="time">鳴らす時間・呼び直すまで・偽の RTP の時計。待つテストだけ速める</param>
        public Rig(TimeProvider? time = null)
        {
            Rtp = new(time);
            var db = new Db(temp.Path("koukan.db"));
            Log = new CallLog(db);
            Emergencies = new EmergencyLog(db, TimeProvider.System);
            Directory.CreateDirectory(Path.Combine(Spool, "voicemail"));
            Directory.CreateDirectory(Path.Combine(Spool, "fax"));
            File.WriteAllBytes(temp.Path("greeting.ulaw"), Enumerable.Repeat((byte)0xFF, 160).ToArray());
            // 202 は外へかけられない
            var config = new PhoneConfig(["201", "202"], ["201"], IPAddress.Parse("192.168.1.5"), IPAddress.Parse("203.0.113.10"), "secrets", (10000, 10039),
                Hgw.EndPoint.Address, "3");
            var calling = new CallFlowConfig(TimeSpan.FromSeconds(2), Spool, temp.Path("greeting.ulaw"), 180);
            Switch = new PhoneSwitch(Ua, Registrar, Rtp, config, Log, Emergencies, Faxes, calling, NullLogger<PhoneSwitch>.Instance, time);
            Switch.Completed += call =>
            {
                lock (Completed) Completed.Add(call);
                return Task.CompletedTask;
            };
        }

        public Task StartAsync(CancellationToken ct) => Switch.StartAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await Switch.StopAsync(CancellationToken.None);
            Switch.Dispose();
            temp.Dispose();
        }

        /// <summary>開いた順の RTP (着信は HGW・内線、発信は内線・相手)</summary>
        public FakeRtp Opened(int index) => Rtp.Opened.ElementAt(index);

        /// <summary>着信が終わって履歴の結果が決まるのを待つ</summary>
        public async Task<Call> CompletedAsync(CancellationToken ct)
        {
            for (var i = 0; i < 200; i++)
            {
                lock (Completed)
                    if (Completed.Count > 0) return Completed[0];
                await Task.Delay(25, ct);
            }
            throw new AssertFailedException("着信が終わりませんでした");
        }
    }

    static SipContact Contact(string ext, string host) =>
        new(ext, $"sip:{ext}@{host}:5061;transport=tls", new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse(host), 5061), host), DateTimeOffset.UtcNow.AddMinutes(10), "reg-" + host);

    static FakeDialog FromHgw() => new(Hgw, "0312345678", "3", HgwOffer);

    static FakeDialog FromPhone(string extension, string number, string? offer = null, string host = "198.51.100.7") =>
        new(new SipPeer(SipTransportKind.Tls, new IPEndPoint(IPAddress.Parse(host), 40000), "c1"), extension, number, offer ?? PhoneOffer());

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
    public async Task HGWからの着信を内線の登録先を全部呼んで最初に出たものとつなぐ()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        rig.Registrar.Contacts["202"] = [Contact("202", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);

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

        outsideDialog.Raise(new SipAnswered(PhoneAnswer(outside.Sdp)));
        Assert.AreEqual("hangup", (await insideDialog.NextAsync(Ct)).Action);
        var (action, answer) = await hgw.NextAsync(Ct);
        Assert.AreEqual("accept", action);
        var a = SessionDescription.Parse(answer!);
        Assert.AreEqual("PCMU", a.Media[0].Formats[0].Name);
        Assert.AreEqual("192.168.1.5", a.Media[0].Address ?? a.Address);

        // 両側の RTP が設定され、音が渡る
        var hgwRtp = rig.Opened(0);
        var phoneRtp = rig.Opened(1);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("192.168.1.1"), 20000), hgwRtp.Parameters!.Remote);
        Assert.AreEqual(0, hgwRtp.Parameters.PayloadType);
        Assert.AreEqual(101, hgwRtp.Parameters.DtmfPayloadType);
        Assert.IsNull(hgwRtp.Parameters.SendKey);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4002), phoneRtp.Parameters!.Remote);
        Assert.AreEqual("opus", phoneRtp.Parameters.Codec.Info.Name);
        Assert.AreSequenceEqual(Convert.FromBase64String(offer.Media[0].Crypto![0].KeyParams)[..16], phoneRtp.Parameters.SendKey!.MasterKey);
        Assert.AreEqual(phoneRtp.Level, await hgwRtp.Sent.Reader.ReadAsync(Ct));
        Assert.AreEqual(hgwRtp.Level, await phoneRtp.Sent.Reader.ReadAsync(Ct));
        phoneRtp.DtmfIn.Writer.TryWrite(new('5', TimeSpan.FromMilliseconds(100)));
        Assert.AreEqual('5', await hgwRtp.DtmfSent.Reader.ReadAsync(Ct));

        // 保留 (re-INVITE) の答えには、出た相手 (外) に見せた住所を書く
        outsideDialog.Raise(new SipReoffered(PhoneOffer().Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal)));
        var (reanswer, resdp) = await outsideDialog.NextAsync(Ct);
        Assert.AreEqual("reanswer", reanswer);
        Assert.AreEqual("203.0.113.10", SessionDescription.Parse(resdp!).Media[0].Address ?? SessionDescription.Parse(resdp!).Address);

        // HGW が切ったら内線も切り、応答として残す
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await outsideDialog.NextAsync(Ct)).Action);
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual(Outcomes.Answered, call.Outcome);
        Assert.AreEqual("201", call.AnsweredBy);
        Assert.AreEqual("0312345678", call.Number);
    }

    [TestMethod]
    public async Task 非通知の着信は内線にanonymousと見せ履歴に番号を残さない()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        // SIP の層が非通知を空の番号にする (Koukan.Sip.Tests)
        var hgw = new FakeDialog(Hgw, "", "3", HgwOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (invite, _) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("anonymous", invite.FromUser);
        Assert.IsNull(invite.FromDisplayName);
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual("", call.Number);
        Assert.AreEqual("番号非通知", Koukan.Slices.Format.Who(call));
    }

    [TestMethod]
    public async Task HGWでない住所からのUDPの着信は断る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var other = new FakeDialog(new SipPeer(SipTransportKind.Udp, new IPEndPoint(IPAddress.Parse("192.168.1.30"), 5060)), "0312345678", "3", HgwOffer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(other, Ct);
        Assert.AreEqual("reject 403", (await other.NextAsync(Ct)).Action);
        Assert.IsEmpty(rig.Log.List());
    }

    [TestMethod]
    public async Task 二つの登録先がほぼ同時に出たら片方を切る()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (first, firstDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        var (second, secondDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        firstDialog.Raise(new SipAnswered(PhoneAnswer(first.Sdp)));
        secondDialog.Raise(new SipAnswered(PhoneAnswer(second.Sdp)));
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);
        // どちらが先に届くかは決まらないので、後のほうが切られる
        using var other = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cut = await Task.WhenAny(firstDialog.NextAsync(other.Token), secondDialog.NextAsync(other.Token));
        Assert.AreEqual("hangup", (await cut).Action);
        await other.CancelAsync();
    }

    [TestMethod]
    public async Task 止めるときはつながった通話の両側を切る()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        phone.Raise(new SipAnswered(PhoneAnswer(invite.Sdp)));
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);

        var stop = rig.Switch.StopAsync(Ct);
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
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
        var hgw = FromHgw();
        hgw.AcceptFails = acceptFails;
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        phone.Raise(new SipAnswered(PhoneAnswer(invite.Sdp)));
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);
        if (!acceptFails) rig.Opened(1).ReadFails = true;
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 誰も居なければ留守電に出て案内とピーの後に録る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);
        // 案内 (μ-law の 0xFF は 0) の後にピー
        var hgwRtp = rig.Opened(0);
        Assert.AreEqual(0, await hgwRtp.Sent.Reader.ReadAsync(Ct));
        // 1 秒 (WAV で 16,044 バイト) 録れるまで待ってから HGW が切る
        var wav = Path.Combine(rig.Spool, "voicemail");
        for (var i = 0; i < 500 && !(Directory.Exists(wav) && Directory.EnumerateFiles(wav).Any(p => new FileInfo(p).Length >= 16_044)); i++) await Task.Delay(20, Ct);
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual(Outcomes.Voicemail, call.Outcome);
        Assert.AreEqual(PhoneSwitch.VoicemailFile(call.Id), call.File);
        Assert.IsGreaterThanOrEqualTo(16_044, new FileInfo(Path.Combine(rig.Spool, call.File!)).Length);
    }

    [TestMethod]
    public async Task 全部の登録先が断るか鳴らす時間が過ぎたら留守電に出る()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (_, first) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        var (_, second) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        first.Raise(new SipEnded(SipEndReason.Rejected, 480));
        second.Raise(new SipEnded(SipEndReason.Rejected, 486));
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);

        // 鳴らす時間 (2 秒) が過ぎたら、鳴っている内線を切って留守電に
        var again = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(again, Ct);
        var (_, ringing) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("ring", (await again.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await ringing.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await again.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task つながりの切れた登録先は飛ばしポートが尽きたら503()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7"), Contact("201", "192.168.1.20")];
        rig.Ua.Unreachable.Add(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 5061));
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (invite, _) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("sip:201@192.168.1.20:5061;transport=tls", invite.RequestUri);

        // RTP のポートが尽きたら 503 (487 は CANCEL への応答なので使わない)
        rig.Rtp.Exhausted = true;
        var full = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(full, Ct);
        Assert.AreEqual("reject 503", (await full.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task HGWが呼び出しを止めたら内線へのINVITEも止める()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (_, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
        Assert.AreEqual(Outcomes.Missed, (await rig.CompletedAsync(Ct)).Outcome);
    }

    [TestMethod]
    public async Task 緊急通報の後は留守電にせず内線を呼び直す()
    {
        await using var rig = new Rig(Fast);
        rig.Emergencies.Mark();
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        // 誰も居なくても出ない。登録されたら呼ぶ
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(wait.Token);
        Assert.IsFalse(hgw.Actions.Reader.TryRead(out _));
        // 断られても、鳴らす時間が過ぎても呼び直す
        phone.Raise(new SipEnded(SipEndReason.Rejected, 486));
        var (again, _) = await rig.Ua.Invites.Reader.ReadAsync(wait.Token);
        Assert.AreEqual(invite.RequestUri, again.RequestUri);
        Assert.IsFalse(hgw.Actions.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task 話している間にCNGを聞いたら内線を切ってFAXを受ける()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["201"] = [Contact("201", "198.51.100.7")];
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var (invite, phone) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        phone.Raise(new SipAnswered(PhoneAnswer(invite.Sdp)));
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);

        rig.Faxes.Cng = true;
        Assert.AreEqual("hangup", (await phone.NextAsync(Ct)).Action);
        var (options, fax) = await rig.Faxes.NextAsync(Ct);
        Assert.IsFalse(options.Sending);
        Assert.AreEqual(Path.Combine(rig.Spool, "fax"), Path.GetDirectoryName(options.TiffPath));
        // 内線を切っても HGW はつないだまま
        Assert.IsFalse(hgw.Actions.Reader.TryRead(out _));
        fax.Complete(new FaxResult(true, 2, 0, null));
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual(Outcomes.Fax, call.Outcome);
        Assert.AreEqual(PhoneSwitch.FaxFile(call.Id), call.File);
    }

    [TestMethod]
    public async Task 留守電の間にCNGを聞いたらFAXを受け途中で切れたら失敗とする()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        Assert.AreEqual("ring", (await hgw.NextAsync(Ct)).Action);
        Assert.AreEqual("accept", (await hgw.NextAsync(Ct)).Action);
        rig.Faxes.Cng = true;
        var (options, fax) = await rig.Faxes.NextAsync(Ct);
        Assert.IsFalse(options.Sending);
        // FAX が音を受け始めてから切る
        for (var i = 0; i < 200 && Volatile.Read(ref fax.Frames) == 0; i++) await Task.Delay(10, Ct);
        Assert.AreNotEqual(0, Volatile.Read(ref fax.Frames));
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual(Outcomes.FaxFailed, call.Outcome);
    }

    [TestMethod]
    public async Task 留守電を残さずに切れたら短い録音は消す()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var folder = Path.Combine(rig.Spool, "voicemail");
        for (var i = 0; i < 500 && !Directory.EnumerateFiles(folder).Any(); i++) await Task.Delay(10, Ct);
        Assert.HasCount(1, Directory.GetFiles(folder));
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual(Outcomes.Missed, (await rig.CompletedAsync(Ct)).Outcome);
        Assert.IsEmpty(Directory.GetFiles(folder));
    }

    [TestMethod]
    public async Task FAXを受けられなければ空のTIFFは消し録れた声は残す()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var hgw = FromHgw();
        await rig.Ua.IncomingChannel.Writer.WriteAsync(hgw, Ct);
        var folder = Path.Combine(rig.Spool, "voicemail");
        for (var i = 0; i < 500 && !Directory.EnumerateFiles(folder).Any(p => new FileInfo(p).Length >= 16_044); i++) await Task.Delay(20, Ct);
        rig.Faxes.Cng = true;
        var (options, fax) = await rig.Faxes.NextAsync(Ct);
        await File.WriteAllBytesAsync(options.TiffPath, [], Ct);
        fax.Complete(new FaxResult(false, 0, 49, null));
        var call = await rig.CompletedAsync(Ct);
        Assert.AreEqual(Outcomes.Voicemail, call.Outcome);
        Assert.IsTrue(File.Exists(Path.Combine(rig.Spool, call.File!)));
        Assert.IsFalse(File.Exists(options.TiffPath));
    }

    [TestMethod]
    public async Task 内線からの発信をHGWへ認証つきで出す()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "0312345678");
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);

        var (invite, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("sip:0312345678@192.168.1.1", invite.RequestUri);
        Assert.AreEqual(Hgw, invite.To);
        Assert.AreEqual("3", invite.FromUser);
        Assert.AreEqual("3", invite.Account!.User);
        var offer = SessionDescription.Parse(invite.Sdp);
        Assert.AreEqual("RTP/AVP", offer.Media[0].Protocol);
        Assert.AreEqual("PCMU", offer.Media[0].Formats[0].Name);
        Assert.AreEqual("192.168.1.5", offer.Media[0].Address ?? offer.Address);

        // 早期のメディア (183 と SDP) は内線にも 183 と答えで返し、出る前から音を渡す
        hgw.Raise(new SipProvisional(183, HgwOffer));
        var (progress, early) = await phone.NextAsync(Ct);
        Assert.AreEqual("progress", progress);
        var phoneRtp = rig.Opened(0);
        var hgwRtp = rig.Opened(1);
        Assert.AreEqual(hgwRtp.Level, await phoneRtp.Sent.Reader.ReadAsync(Ct));
        hgw.Raise(new SipAnswered(HgwOffer));
        var (action, answer) = await phone.NextAsync(Ct);
        Assert.AreEqual("accept", action);
        Assert.AreEqual(early, answer);
        var a = SessionDescription.Parse(answer!);
        Assert.AreEqual("opus", a.Media[0].Formats[0].Name);
        Assert.AreEqual("203.0.113.10", a.Media[0].Address ?? a.Address);
        Assert.AreSequenceEqual(Convert.FromBase64String(PhoneKey)[..16], phoneRtp.Parameters!.ReceiveKey!.MasterKey);

        // 内線が保留 (re-INVITE) にしても答え、保留の間は内線へ送らない
        phone.Raise(new SipReoffered(PhoneOffer().Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal)));
        var (reanswer, sdp) = await phone.NextAsync(Ct);
        Assert.AreEqual("reanswer", reanswer);
        Assert.AreEqual(MediaDirection.RecvOnly, SessionDescription.Parse(sdp!).Media[0].Direction);
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.RecvOnly, phoneRtp.Parameters!.Direction);

        // 合わない re-INVITE (SRTP でない) は 488 と Warning 302 で断り、通話は続ける
        phone.Raise(new SipReoffered(PhoneOffer("RTP/AVP")));
        Assert.AreEqual("rejectreoffer 488 302", (await phone.NextAsync(Ct)).Action);

        // 取り消された re-INVITE (住所の変わり) は、前の送り先に戻して続ける
        phone.ReofferCancelled = true;
        phone.Raise(new SipReoffered(PhoneOffer().Replace("m=audio 4000", "m=audio 4100", StringComparison.Ordinal)));
        Assert.AreEqual("reanswer", (await phone.NextAsync(Ct)).Action);
        var before = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4000);
        for (var i = 0; i < 50 && !before.Equals(phoneRtp.Parameters!.Remote); i++) await Task.Delay(20, Ct);
        Assert.AreEqual(before, phoneRtp.Parameters!.Remote);

        phone.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 早期のメディアの後に断られたら内線にも断る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "0312345678");
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        // sendonly の早期のメディア (案内) も、保留音に替えずにそのまま渡す
        hgw.Raise(new SipProvisional(183, HgwOffer.Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal)));
        Assert.AreEqual("progress", (await phone.NextAsync(Ct)).Action);
        for (var i = 0; i < 5; i++) Assert.AreEqual(rig.Opened(1).Level, await rig.Opened(0).Sent.Reader.ReadAsync(Ct));
        // 早期のメディアの後の 180 は返さない (呼び出し音に替えて案内を止める電話機がある)
        hgw.Raise(new SipProvisional(180, null));
        hgw.Raise(new SipEnded(SipEndReason.Rejected, 486));
        Assert.AreEqual("reject 486", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 早期のメディアの途中で音を渡せなくなったら503で断り相手を切る()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "0312345678");
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        hgw.Raise(new SipProvisional(183, HgwOffer));
        Assert.AreEqual("progress", (await phone.NextAsync(Ct)).Action);
        rig.Opened(1).ReadFails = true;
        Assert.AreEqual("reject 503", (await phone.NextAsync(Ct)).Action);
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 同時に鳴らす登録先の早期のメディアは使わない()
    {
        await using var rig = new Rig();
        rig.Registrar.Contacts["202"] = [Contact("202", "198.51.100.7"), Contact("202", "192.168.1.20")];
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "202");
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (first, firstDialog) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual("201", first.FromUser);
        firstDialog.Raise(new SipProvisional(183, PhoneAnswer(first.Sdp)));
        Assert.AreEqual("ring", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 答えの向きは逆にし古い書き方の保留では送り先を変えず送らない()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "0312345678");
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        // HGW が recvonly で答えたら、こちらは送るだけ
        hgw.Raise(new SipAnswered(HgwOffer.Replace("a=sendrecv", "a=recvonly", StringComparison.Ordinal)));
        Assert.AreEqual("accept", (await phone.NextAsync(Ct)).Action);
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.SendOnly, rig.Opened(1).Parameters!.Direction);

        phone.Raise(new SipReoffered(PhoneOffer().Replace("c=IN IP4 198.51.100.7", "c=IN IP4 0.0.0.0", StringComparison.Ordinal)));
        Assert.AreEqual("reanswer", (await phone.NextAsync(Ct)).Action);
        var phoneRtp = rig.Opened(0);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 4000), phoneRtp.Parameters!.Remote);
        Assert.AreEqual(Koukan.Media.Rtp.RtpDirection.RecvOnly, phoneRtp.Parameters.Direction);
    }

    [TestMethod]
    public async Task Opusでも8000のtelephone_eventを選ぶ()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var offer = PhoneOffer().Replace("telephone-event/48000", "telephone-event/8000", StringComparison.Ordinal);
        var phone = FromPhone("201", "0312345678", offer);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (_, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        hgw.Raise(new SipAnswered(HgwOffer));
        Assert.AreEqual("accept", (await phone.NextAsync(Ct)).Action);
        var p = rig.Opened(0).Parameters!;
        Assert.AreEqual("opus", p.Codec.Info.Name);
        Assert.AreEqual(101, p.DtmfPayloadType);
        Assert.AreEqual(8000, p.DtmfClockRate);
    }

    [TestMethod]
    public async Task 内線のSRTPでない呼びは488()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("201", "0312345678", PhoneOffer("RTP/AVP"));
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        Assert.AreEqual("reject 488 302", (await phone.NextAsync(Ct)).Action);
    }

    [TestMethod]
    public async Task 番号の決まりで断るものはHGWへ出さない()
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        async Task<string> Rejected(string extension, string number)
        {
            var phone = FromPhone(extension, number);
            await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
            return (await phone.NextAsync(Ct)).Action;
        }
        Assert.AreEqual("reject 403", await Rejected("201", "0570123456"));
        Assert.AreEqual("reject 403", await Rejected("201", "18400312345678"));
        Assert.AreEqual("reject 404", await Rejected("201", "*31#0101234567"));
        // 202 は外へかけられない。内線どうしは登録が無ければ 480
        Assert.AreEqual("reject 403", await Rejected("202", "0312345678"));
        Assert.AreEqual("reject 480", await Rejected("201", "202"));
        Assert.IsFalse(rig.Ua.Invites.Reader.TryRead(out _));
    }

    [TestMethod]
    [DataRow("110")]
    [DataRow("184119")]
    [DataRow("186110")]
    public async Task 緊急通報は外線を許していない内線からも出し時刻を残す(string number)
    {
        await using var rig = new Rig();
        await rig.StartAsync(Ct);
        var phone = FromPhone("202", number);
        await rig.Ua.IncomingChannel.Writer.WriteAsync(phone, Ct);
        var (invite, hgw) = await rig.Ua.Invites.Reader.ReadAsync(Ct);
        Assert.AreEqual($"sip:{number}@192.168.1.1", invite.RequestUri);
        Assert.IsTrue(rig.Emergencies.Recent());
        hgw.Raise(new SipEnded(SipEndReason.Rejected, 404));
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
        var credentials = new PhoneCredentials(new PhoneConfig(["201", "202"], [], IPAddress.Loopback, null, temp.Path("sip"), (10000, 10039), IPAddress.Loopback, "3"));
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
        var withCerts = new PhoneCredentials(new PhoneConfig(["201", "202"], [], IPAddress.Loopback, null, temp.Path("sip"), (10000, 10039), IPAddress.Loopback, "3"));
        Assert.AreEqual("201", withCerts.ExtensionOf(phone));
        Assert.AreEqual("201", withCerts.ExtensionOf(tablet));
        // CN が同じでも、並べていない証明書 (外した端末) は通さない
        Assert.IsNull(withCerts.ExtensionOf(removed));
    }
}
