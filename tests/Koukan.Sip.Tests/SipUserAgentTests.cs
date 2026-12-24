using System.Text;

namespace Koukan.Sip.Tests;

/// <summary>偽の相手 (HGW と内線) と UA のやりとり</summary>
[TestClass]
public sealed class SipUserAgentTests
{
    public TestContext TestContext { get; set; } = null!;

    sealed class Harness : IAsyncDisposable
    {
        public Harness(SipTimers? timers = null)
        {
            Registrar = new SipRegistrar(Credentials, Bans, "koukan", u => u is "110" or "184119");
            Ua = new SipUserAgent([Trunk, Phone], Registrar, timers ?? SipTransactionTests.Slow);
        }

        /// <summary>HGW (UDP)</summary>
        public FakeTransport Trunk { get; } = new(SipTransportKind.Udp);

        /// <summary>内線 201 (TLS)</summary>
        public FakeTransport Phone { get; } = new(SipTransportKind.Tls) { Certificate = TestCerts.Shared.Phone201 };

        public TestCredentials Credentials { get; } = new();

        public SipBans Bans { get; } = new();

        public SipRegistrar Registrar { get; }

        public SipUserAgent Ua { get; }

        public async ValueTask DisposeAsync() => await Ua.DisposeAsync();
    }

    internal const string Sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.10\r\ns=-\r\nc=IN IP4 192.0.2.10\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n";

    internal static SipMessage Invite(string branch = "z9hG4bKa1", string? sdp = Sdp, string callId = "in-1", string uri = "sip:201@127.0.0.1:5070")
    {
        var m = new SipMessage { Method = "INVITE", RequestUri = uri };
        m.Headers.Add("Via", $"SIP/2.0/UDP 192.0.2.10:5060;rport;branch={branch}");
        m.Headers.Add("Max-Forwards", "70");
        m.Headers.Add("From", "\"Taro\" <sip:0312345678@192.0.2.10>;tag=as1");
        m.Headers.Add("To", "<sip:201@127.0.0.1>");
        m.Headers.Add("Contact", "<sip:hgw@192.0.2.10:5060>");
        m.Headers.Add("Call-ID", callId);
        m.Headers.Add("CSeq", "102 INVITE");
        if (sdp is not null)
        {
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
        }
        return m;
    }

    /// <summary>相手の側からダイアログの中の要求を作る (To はこちらの tag つき)</summary>
    static SipMessage InDialog(SipMessage invite, SipMessage ok, string method, uint cseq, string? sdp = null)
    {
        var m = new SipMessage { Method = method, RequestUri = SipSyntax.ParseNameAddr(ok.Headers.Get("Contact")!)!.Uri };
        m.Headers.Add("Via", $"SIP/2.0/UDP 192.0.2.10:5060;branch={SipBuild.NewBranch()}");
        m.Headers.Add("From", invite.Headers.Get("From")!);
        m.Headers.Add("To", ok.Headers.Get("To")!);
        m.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
        m.Headers.Add("CSeq", $"{cseq} {method}");
        if (sdp is not null)
        {
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = Encoding.UTF8.GetBytes(sdp);
        }
        return m;
    }

    async Task<ISipDialog> NextIncomingAsync(Harness h)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        return await h.Ua.Incoming.ReadAsync(cts.Token);
    }

    async Task<SipDialogEvent> NextEventAsync(ISipDialog d)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        return await d.Events.ReadAsync(cts.Token);
    }

    /// <summary>100 を読み飛ばして次の応答か要求</summary>
    static async Task<SipMessage> NextAsync(FakeTransport t)
    {
        while (true)
        {
            var m = await t.NextAsync();
            if (m.StatusCode != 100) return m;
        }
    }

    [TestMethod]
    public async Task トランクからの着信に出てBYEで終わる()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        Assert.AreEqual("0312345678", d.RemoteUser);
        Assert.AreEqual("Taro", d.RemoteDisplayName);
        Assert.AreEqual("201", d.LocalUser);
        Assert.AreEqual(Sdp, d.RemoteSdp);
        await d.RingAsync(null, default);
        Assert.AreEqual(180, (await NextAsync(h.Trunk)).StatusCode);
        // 早期のメディアは 183 と SDP
        await d.RingAsync("v=0\r\n", default);
        var progress = await NextAsync(h.Trunk);
        Assert.AreEqual(183, progress.StatusCode);
        Assert.AreEqual("v=0\r\n", Encoding.UTF8.GetString(progress.Body.Span));
        var accept = d.AcceptAsync("v=0\r\n", default).AsTask();
        var ok = await NextAsync(h.Trunk);
        Assert.AreEqual(200, ok.StatusCode);
        Assert.AreEqual("v=0\r\n", Encoding.UTF8.GetString(ok.Body.Span));
        // ACK が来るまで 2xx を再送する
        Assert.AreEqual(200, (await h.Trunk.NextAsync()).StatusCode);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        await accept.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        h.Trunk.Deliver(InDialog(invite, ok, "BYE", 103));
        SipMessage byeOk;
        do byeOk = await h.Trunk.NextAsync(); while (SipBuild.CSeq(byeOk).Method != "BYE");
        Assert.AreEqual(200, byeOk.StatusCode);
        Assert.AreEqual(new SipEnded(SipEndReason.RemoteHangUp), await NextEventAsync(d));
        Assert.AreEqual(0, h.Ua.DialogCount);
    }

    [TestMethod]
    public async Task SDPの無いINVITEは488で断る()
    {
        await using var h = new Harness();
        h.Trunk.Deliver(Invite(sdp: null));
        Assert.AreEqual(488, (await NextAsync(h.Trunk)).StatusCode);
        Assert.IsFalse(h.Ua.Incoming.TryRead(out _));
    }

    [TestMethod]
    public async Task 内線からのINVITEは407で認証してから出す()
    {
        await using var h = new Harness();
        var invite = Invite(uri: "sip:0312345678@koukan.test");
        h.Phone.Deliver(invite);
        var challenge = await NextAsync(h.Phone);
        Assert.AreEqual(407, challenge.StatusCode);
        h.Phone.Deliver(new SipMessage { Method = "ACK", RequestUri = invite.RequestUri }.Also(a =>
        {
            a.Headers.Add("Via", invite.Headers.Get("Via")!);
            a.Headers.Add("From", invite.Headers.Get("From")!);
            a.Headers.Add("To", challenge.Headers.Get("To")!);
            a.Headers.Add("Call-ID", "in-1");
            a.Headers.Add("CSeq", "102 ACK");
        }));
        var again = Invite("z9hG4bKa2", uri: "sip:0312345678@koukan.test");
        again.Headers.Set("CSeq", "103 INVITE");
        again.Headers.Add("Proxy-Authorization", DigestClient.Answer(challenge.Headers.Get("Proxy-Authenticate")!, "201", "pw-201", "INVITE", again.RequestUri!));
        h.Phone.Deliver(again);
        var d = await NextIncomingAsync(h);
        Assert.AreEqual("201", d.RemoteUser);
        Assert.AreEqual("0312345678", d.LocalUser);
        Assert.AreEqual(SipTransportKind.Tls, d.Peer.Transport);
    }

    [TestMethod]
    public async Task 着信のCANCELには487を返して終わる()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        var cancel = new SipMessage { Method = "CANCEL", RequestUri = invite.RequestUri };
        cancel.Headers.Add("Via", invite.Headers.Get("Via")!);
        cancel.Headers.Add("From", invite.Headers.Get("From")!);
        cancel.Headers.Add("To", invite.Headers.Get("To")!);
        cancel.Headers.Add("Call-ID", "in-1");
        cancel.Headers.Add("CSeq", "102 CANCEL");
        h.Trunk.Deliver(cancel);
        int[] codes = [(await NextAsync(h.Trunk)).StatusCode, (await NextAsync(h.Trunk)).StatusCode];
        Array.Sort(codes);
        Assert.AreSequenceEqual(new[] { 200, 487 }, codes);
        Assert.AreEqual(new SipEnded(SipEndReason.RemoteHangUp), await NextEventAsync(d));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await d.AcceptAsync(Sdp, default));
    }

    [TestMethod]
    public async Task re_INVITEに答えSDPが無ければ488()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        var accept = d.AcceptAsync(Sdp, default).AsTask();
        var ok = await NextAsync(h.Trunk);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        await accept.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        h.Trunk.Deliver(InDialog(invite, ok, "INVITE", 103));
        Assert.AreEqual(488, (await ResponseToAsync(h.Trunk, 103)).StatusCode);
        // 合わない申し出は呼ぶ側が断り、通話は続く
        var rejected = InDialog(invite, ok, "INVITE", 104, "v=0\r\n");
        rejected.Headers.Add("Contact", "<sip:moved@192.0.2.99:5060>");
        h.Trunk.Deliver(rejected);
        await NextEventAsync(d);
        await d.RejectReofferAsync(488, 305, default);
        var refused = await ResponseToAsync(h.Trunk, 104);
        Assert.AreEqual(488, refused.StatusCode);
        Assert.AreEqual("305 127.0.0.1 \"Incompatible media format\"", refused.Headers.Get("Warning"));
        h.Trunk.Deliver(InDialog(invite, ok, "INVITE", 105, "v=0\r\na=sendonly\r\n"));
        Assert.AreEqual(new SipReoffered("v=0\r\na=sendonly\r\n"), await NextEventAsync(d));
        var answer = d.AnswerReofferAsync("v=0\r\na=recvonly\r\n", default).AsTask();
        Assert.AreEqual(200, (await ResponseToAsync(h.Trunk, 105)).StatusCode);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 105));
        await answer.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        // 古い CSeq は 500
        h.Trunk.Deliver(InDialog(invite, ok, "BYE", 105));
        Assert.AreEqual(500, (await ResponseToAsync(h.Trunk, 105, "BYE")).StatusCode);
        // 断った re-INVITE の Contact には送らない
        await d.HangUpAsync(default);
        SipMessage bye;
        do bye = await h.Trunk.NextAsync(); while (bye.Method != "BYE");
        Assert.AreEqual("sip:hgw@192.0.2.10:5060", bye.RequestUri);
    }

    /// <summary>その CSeq への最終の応答 (前の 2xx の再送などは読み飛ばす)</summary>
    static async Task<SipMessage> ResponseToAsync(FakeTransport t, uint cseq, string method = "INVITE")
    {
        while (true)
        {
            var m = await t.NextAsync();
            if (!m.IsRequest && m.StatusCode >= 200 && SipBuild.CSeq(m) == (cseq, method)) return m;
        }
    }

    [TestMethod]
    public async Task re_INVITEのCANCELには487を返す()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        var accept = d.AcceptAsync(Sdp, default).AsTask();
        var ok = await NextAsync(h.Trunk);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        await accept.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        var reinvite = InDialog(invite, ok, "INVITE", 103, Sdp);
        h.Trunk.Deliver(reinvite);
        await NextEventAsync(d);
        var cancel = InDialog(invite, ok, "CANCEL", 103);
        cancel.Headers.Set("Via", reinvite.Headers.Get("Via")!);
        h.Trunk.Deliver(cancel);
        Assert.AreEqual(200, (await ResponseToAsync(h.Trunk, 103, "CANCEL")).StatusCode);
        Assert.AreEqual(487, (await ResponseToAsync(h.Trunk, 103)).StatusCode);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await d.AnswerReofferAsync(Sdp, default));
    }

    [TestMethod]
    public async Task 一〇〇だけの後に切ってもCANCELを送る()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 100));
        await d.HangUpAsync(default);
        Assert.AreEqual("CANCEL", (await h.Phone.NextAsync()).Method);
    }

    [TestMethod]
    public async Task 二百を送ってACKの前に切るとACKを待ってからBYE()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        _ = d.AcceptAsync(Sdp, default).AsTask();
        var ok = await NextAsync(h.Trunk);
        await d.HangUpAsync(default);
        Assert.AreEqual(new SipEnded(SipEndReason.LocalHangUp), await NextEventAsync(d));
        // ACK が来るまでは BYE を出さず 200 を再送する
        Assert.AreEqual(200, (await h.Trunk.NextAsync()).StatusCode);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        SipMessage m;
        do m = await h.Trunk.NextAsync(); while (m.Method != "BYE");
        Assert.AreEqual((2u, "BYE"), SipBuild.CSeq(m));
    }

    [TestMethod]
    public async Task ACKが来なければBYEで切りFailedにする()
    {
        await using var h = new Harness(SipTransactionTests.Fast);
        h.Trunk.Deliver(Invite());
        var d = await NextIncomingAsync(h);
        await d.AcceptAsync(Sdp, default);
        Assert.AreEqual(new SipEnded(SipEndReason.Failed), await NextEventAsync(d));
        SipMessage m;
        do m = await h.Trunk.NextAsync(); while (m.Method != "BYE");
        Assert.AreEqual("sip:hgw@192.0.2.10:5060", m.RequestUri);
    }

    static async Task<(SipUserAgent Ua, ISipDialog Dialog, SipMessage Invite)> CallPhoneAsync(Harness h)
    {
        var to = h.Phone.Peer;
        var d = await h.Ua.InviteAsync(new SipInvite("sip:201@10.0.0.2:50000;transport=tls", to, "0312345678", "Taro", Sdp), default);
        var invite = await h.Phone.NextAsync();
        Assert.AreEqual("INVITE", invite.Method);
        Assert.AreEqual("sip:201@10.0.0.2:50000;transport=tls", invite.RequestUri);
        Assert.StartsWith("SIP/2.0/TLS 127.0.0.1:5070;branch=z9hG4bK", invite.Headers.Get("Via")!);
        Assert.AreEqual("\"Taro\" <sip:0312345678@127.0.0.1>", invite.Headers.Get("From")!.Split(';')[0]);
        return (h.Ua, d, invite);
    }

    static SipMessage PhoneResponse(SipMessage invite, int code, string? sdp = null)
    {
        var r = SipBuild.Response(invite, code, "ph1");
        if (code is > 100 and < 300) r.Headers.Add("Contact", "<sip:201@10.0.0.2:50000;transport=tls>");
        if (sdp is not null)
        {
            r.Headers.Add("Content-Type", "application/sdp");
            r.Body = Encoding.UTF8.GetBytes(sdp);
        }
        return r;
    }

    [TestMethod]
    public async Task 内線へかけて出たらACKしBYEで切る()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 180));
        Assert.AreEqual(new SipProvisional(180, null), await NextEventAsync(d));
        var ok = PhoneResponse(invite, 200, Sdp);
        h.Phone.Deliver(ok);
        Assert.AreEqual(new SipAnswered(Sdp), await NextEventAsync(d));
        var ack = await h.Phone.NextAsync();
        Assert.AreEqual("ACK", ack.Method);
        Assert.AreEqual((1u, "ACK"), SipBuild.CSeq(ack));
        Assert.AreNotEqual(SipBuild.TopVia(invite).Branch, SipBuild.TopVia(ack).Branch);
        Assert.AreEqual("ph1", SipSyntax.ParseNameAddr(ack.Headers.Get("To")!)!.Tag);
        // 2xx の再送には ACK を返し直す
        h.Phone.Deliver(ok);
        Assert.AreEqual("ACK", (await h.Phone.NextAsync()).Method);
        await d.HangUpAsync(default);
        var bye = await h.Phone.NextAsync();
        Assert.AreEqual("BYE", bye.Method);
        Assert.AreEqual((2u, "BYE"), SipBuild.CSeq(bye));
        Assert.AreEqual(new SipEnded(SipEndReason.LocalHangUp), await NextEventAsync(d));
    }

    [TestMethod]
    public async Task 鳴っている内線を切るとCANCELを送る()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 180));
        await NextEventAsync(d);
        await d.HangUpAsync(default);
        Assert.AreEqual(new SipEnded(SipEndReason.LocalHangUp), await NextEventAsync(d));
        var cancel = await h.Phone.NextAsync();
        Assert.AreEqual("CANCEL", cancel.Method);
        Assert.AreEqual(SipBuild.TopVia(invite).Branch, SipBuild.TopVia(cancel).Branch);
        h.Phone.Deliver(SipBuild.Response(cancel, 200, "ph1"));
        h.Phone.Deliver(PhoneResponse(invite, 487));
        Assert.AreEqual("ACK", (await h.Phone.NextAsync()).Method);
    }

    [TestMethod]
    public async Task 一xxの前に切ると届いてからCANCELを送る()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        await d.HangUpAsync(default);
        Assert.IsNull(await h.Phone.NothingAsync());
        h.Phone.Deliver(PhoneResponse(invite, 180));
        Assert.AreEqual("CANCEL", (await h.Phone.NextAsync()).Method);
    }

    [TestMethod]
    public async Task 断られたらRejectedで終わる()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 486));
        Assert.AreEqual(new SipEnded(SipEndReason.Rejected, 486), await NextEventAsync(d));
    }

    [TestMethod]
    public async Task ほかの証明書からのダイアログの中の要求は481()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        var ok = PhoneResponse(invite, 200, Sdp);
        h.Phone.Deliver(ok);
        await NextEventAsync(d);
        await h.Phone.NextAsync();
        // 内線 202 の証明書で BYE を送る
        h.Phone.Certificate = TestCerts.Shared.Phone202;
        var bye = new SipMessage { Method = "BYE", RequestUri = "sip:0312345678@127.0.0.1:5070;transport=tls" };
        bye.Headers.Add("Via", "SIP/2.0/TLS 10.0.0.9:5061;branch=z9hG4bKevil");
        bye.Headers.Add("From", ok.Headers.Get("To")!);
        bye.Headers.Add("To", invite.Headers.Get("From")!);
        bye.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
        bye.Headers.Add("CSeq", "1 BYE");
        h.Phone.Deliver(bye);
        Assert.AreEqual(481, (await h.Phone.NextAsync()).StatusCode);
        Assert.IsFalse(d.Events.TryRead(out _));
    }

    [TestMethod]
    public async Task 登録とOPTIONSと知らないメソッド()
    {
        await using var h = new Harness();
        var options = Invite();
        var o = new SipMessage { Method = "OPTIONS", RequestUri = "sip:koukan.test" };
        foreach (var name in new[] { "Via", "From", "To", "Call-ID" }) o.Headers.Add(name, options.Headers.Get(name)!);
        o.Headers.Add("CSeq", "1 OPTIONS");
        h.Phone.Deliver(o);
        var ok = await h.Phone.NextAsync();
        Assert.AreEqual(200, ok.StatusCode);
        Assert.AreEqual(SipUserAgent.Allow, ok.Headers.Get("Allow"));
        var sub = new SipMessage { Method = "SUBSCRIBE", RequestUri = "sip:koukan.test" };
        foreach (var name in new[] { "Via", "From", "To", "Call-ID" }) sub.Headers.Add(name, options.Headers.Get(name)!);
        sub.Headers.Set("Via", "SIP/2.0/TLS 10.0.0.2;branch=z9hG4bKsub");
        sub.Headers.Add("CSeq", "1 SUBSCRIBE");
        h.Phone.Deliver(sub);
        Assert.AreEqual(405, (await h.Phone.NextAsync()).StatusCode);
        // トランクからの REGISTER は受けない
        var reg = new SipMessage { Method = "REGISTER", RequestUri = "sip:127.0.0.1" };
        foreach (var name in new[] { "From", "To", "Call-ID" }) reg.Headers.Add(name, options.Headers.Get(name)!);
        reg.Headers.Add("Via", "SIP/2.0/UDP 192.0.2.10;branch=z9hG4bKreg");
        reg.Headers.Add("CSeq", "1 REGISTER");
        h.Trunk.Deliver(reg);
        Assert.AreEqual(405, (await h.Trunk.NextAsync()).StatusCode);
    }

    [TestMethod]
    public async Task 二百を送れなければFailedで終えて残さない()
    {
        await using var h = new Harness();
        h.Trunk.Deliver(Invite());
        var d = await NextIncomingAsync(h);
        h.Trunk.Broken = true;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await d.AcceptAsync("v=0\r\n", default));
        Assert.AreEqual(new SipEnded(SipEndReason.Failed), await NextEventAsync(d));
        Assert.AreEqual(0, h.Ua.DialogCount);
    }

    [TestMethod]
    public async Task 分かれた先の2つ目の2xxはその宛先とRouteでACKしてBYEで切る()
    {
        await using var h = new Harness();
        var (_, d, invite) = await CallPhoneAsync(h);
        var ok = PhoneResponse(invite, 200, Sdp);
        ok.Headers.Add("Record-Route", "<sip:p1@10.0.0.1;lr>");
        h.Phone.Deliver(ok);
        await NextEventAsync(d);
        Assert.AreEqual("<sip:p1@10.0.0.1;lr>", (await h.Phone.NextAsync()).Headers.Get("Route"));

        var fork = SipBuild.Response(invite, 200, "ph2");
        fork.Headers.Add("Contact", "<sip:201@10.0.0.3:50000;transport=tls>");
        fork.Headers.Add("Record-Route", "<sip:p2@10.0.0.1;lr>, <sip:p3@10.0.0.1;lr>");
        h.Phone.Deliver(fork);
        SipMessage[] sent = [await h.Phone.NextAsync(), await h.Phone.NextAsync()];
        Assert.AreSequenceEqual(new[] { "ACK", "BYE" }, sent.Select(m => m.Method!).Order().ToArray());
        foreach (var m in sent)
        {
            Assert.AreEqual("sip:201@10.0.0.3:50000;transport=tls", m.RequestUri);
            Assert.AreEqual("ph2", SipSyntax.ParseNameAddr(m.Headers.Get("To")!)!.Tag);
            Assert.AreSequenceEqual(new[] { "<sip:p3@10.0.0.1;lr>", "<sip:p2@10.0.0.1;lr>" }, m.Headers.GetAll("Route").ToArray());
        }

        // 出た通話の宛先と Route は変わらない
        await d.HangUpAsync(default);
        var bye = await h.Phone.NextAsync();
        Assert.AreEqual("sip:201@10.0.0.2:50000;transport=tls", bye.RequestUri);
        Assert.AreEqual("<sip:p1@10.0.0.1;lr>", bye.Headers.Get("Route"));
    }

    [TestMethod]
    [DataRow("phone", false, "c2", DisplayName = "切れたと気づく前に同じ端末がつなぎ直した")]
    [DataRow("sipis", false, "c1", DisplayName = "通話中の端末が生きている間に SIPIS が登録し直した")]
    [DataRow("other", true, "c2", DisplayName = "切れた後なら、Call-ID を替えて登録し直しても移る")]
    public async Task 登録した端末の通話だけを新しいつながりへ送る(string device, bool closed, string expected)
    {
        await using var h = new Harness();
        await RegisterAsync(h, "c1", "phone");
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 200, Sdp));
        await NextEventAsync(d);
        await h.Phone.NextAsync();
        if (closed) ((SipDialog)d).OnConnectionClosed("c1");
        await RegisterAsync(h, "c2", device);
        await d.HangUpAsync(default);
        Assert.AreEqual("BYE", (await h.Phone.NextAsync()).Method);
        Assert.AreEqual(expected, h.Phone.LastTo!.ConnectionId);
    }

    [TestMethod]
    public async Task SIPISへ移った通話も端末がつなぎ直せば戻る()
    {
        await using var h = new Harness();
        // 登録より先にかけた通話も、後の登録で端末が分かる
        var (_, d, invite) = await CallPhoneAsync(h);
        h.Phone.Deliver(PhoneResponse(invite, 200, Sdp));
        await NextEventAsync(d);
        await h.Phone.NextAsync();
        await RegisterAsync(h, "c1", "phone");
        ((SipDialog)d).OnConnectionClosed("c1");
        await RegisterAsync(h, "c2", "sipis");
        await RegisterAsync(h, "c3", "phone");
        await d.HangUpAsync(default);
        Assert.AreEqual("BYE", (await h.Phone.NextAsync()).Method);
        Assert.AreEqual("c3", h.Phone.LastTo!.ConnectionId);
    }

    /// <summary>内線 201 の証明書の端末 (REGISTER の Call-ID で見分ける) が、このつながりで登録する</summary>
    static async Task RegisterAsync(Harness h, string connection, string device)
    {
        h.Phone.ConnectionId = connection;
        var reg = new SipMessage { Method = "REGISTER", RequestUri = "sip:koukan.test" };
        reg.Headers.Add("Via", "SIP/2.0/TLS 10.0.0.2:50001;branch=" + SipBuild.NewBranch());
        reg.Headers.Add("From", "<sip:201@koukan.test>;tag=r1");
        reg.Headers.Add("To", "<sip:201@koukan.test>");
        reg.Headers.Add("Call-ID", device);
        reg.Headers.Add("CSeq", "1 REGISTER");
        reg.Headers.Add("Contact", "<sip:201@10.0.0.2:50001;transport=tls>");
        h.Phone.Deliver(reg);
        SipMessage challenge;
        do challenge = await h.Phone.NextAsync(); while (challenge.StatusCode != 401);
        reg.Headers.Set("Via", "SIP/2.0/TLS 10.0.0.2:50001;branch=" + SipBuild.NewBranch());
        reg.Headers.Set("CSeq", "2 REGISTER");
        reg.Headers.Add("Authorization", DigestClient.Answer(challenge.Headers.Get("WWW-Authenticate")!, "201", "pw-201", "REGISTER", "sip:koukan.test"));
        h.Phone.Deliver(reg);
        Assert.AreEqual(200, (await h.Phone.NextAsync()).StatusCode);
    }

    [TestMethod]
    public async Task re_INVITEの後につなぎ直したら200は新しいつながりへ送り直す()
    {
        await using var h = new Harness();
        await RegisterAsync(h, "c1", "phone");
        var (_, d, invite) = await CallPhoneAsync(h);
        var ok = PhoneResponse(invite, 200, Sdp);
        h.Phone.Deliver(ok);
        await NextEventAsync(d);
        var ack = await h.Phone.NextAsync();
        // 内線からの re-INVITE (From と To は逆)
        var reinvite = new SipMessage { Method = "INVITE", RequestUri = SipSyntax.ParseNameAddr(invite.Headers.Get("Contact")!)!.Uri };
        reinvite.Headers.Add("Via", "SIP/2.0/TLS 10.0.0.2:50000;branch=z9hG4bKre1");
        reinvite.Headers.Add("From", ok.Headers.Get("To")!);
        reinvite.Headers.Add("To", ack.Headers.Get("From")!);
        reinvite.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
        reinvite.Headers.Add("CSeq", "5 INVITE");
        reinvite.Headers.Add("Contact", "<sip:201@10.0.0.2:50000;transport=tls>");
        reinvite.Headers.Add("Content-Type", "application/sdp");
        reinvite.Body = Encoding.UTF8.GetBytes(Sdp);
        h.Phone.Deliver(reinvite);
        Assert.IsInstanceOfType<SipReoffered>(await NextEventAsync(d));
        await RegisterAsync(h, "c2", "phone");
        h.Phone.BrokenConnection = "c1";
        var answer = d.AnswerReofferAsync(Sdp, default).AsTask();
        SipMessage resent;
        do resent = await h.Phone.NextAsync(); while (resent.StatusCode != 200);
        Assert.AreEqual("c2", h.Phone.LastTo!.ConnectionId);
        var ack2 = new SipMessage { Method = "ACK", RequestUri = reinvite.RequestUri };
        foreach (var name in new[] { "From", "Call-ID", "Contact" }) ack2.Headers.Add(name, reinvite.Headers.Get(name)!);
        ack2.Headers.Add("Via", "SIP/2.0/TLS 10.0.0.2:50001;branch=z9hG4bKre2");
        ack2.Headers.Add("To", resent.Headers.Get("To")!);
        ack2.Headers.Add("CSeq", "5 ACK");
        h.Phone.Deliver(ack2);
        await answer.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 締め出された内線も緊急通報はかけられる()
    {
        await using var h = new Harness();
        for (var i = 0; i < 5; i++) h.Bans.Fail(TestCerts.Shared.Phone201);
        h.Phone.Deliver(Invite(uri: "sip:0312345678@koukan.test"));
        var refused = await NextAsync(h.Phone);
        Assert.AreEqual(403, refused.StatusCode);
        Assert.IsNotNull(SipSyntax.ParseNameAddr(refused.Headers.Get("To")!)!.Tag);
        // パスワード (407) も聞かずに通す
        h.Phone.Deliver(Invite("z9hG4bKa2", callId: "in-2", uri: "sip:184119@koukan.test"));
        var d = await NextIncomingAsync(h);
        Assert.AreEqual("201", d.RemoteUser);
        Assert.AreEqual("184119", d.LocalUser);
        // 外した端末の証明書は緊急通報でも断る
        h.Credentials.Removed.Add(TestCerts.Shared.Phone201.Thumbprint);
        h.Phone.Deliver(Invite("z9hG4bKa3", callId: "in-3", uri: "sip:110@koukan.test"));
        Assert.AreEqual(403, (await NextAsync(h.Phone)).StatusCode);
    }

    [TestMethod]
    public async Task トランクの通話は別のポートからのBYEで切れない()
    {
        await using var h = new Harness();
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        var accept = d.AcceptAsync(Sdp, default).AsTask();
        var ok = await NextAsync(h.Trunk);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        await accept.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        h.Trunk.From = new System.Net.IPEndPoint(FakeTransport.Phone.EndPoint.Address, 5999);
        h.Trunk.Deliver(InDialog(invite, ok, "BYE", 103));
        SipMessage reply;
        do reply = await h.Trunk.NextAsync(); while (SipBuild.CSeq(reply).Method != "BYE");
        Assert.AreEqual(481, reply.StatusCode);
        Assert.AreEqual(1, h.Ua.DialogCount);
    }

    [TestMethod]
    public async Task HGWからの着信を切るBYEの401には登録の資格で答える()
    {
        await using var h = new Harness();
        var hgw = new SipDigest("hgw", TimeProvider.System);
        h.Ua.Register(new SipAccount(h.Trunk.From, "3", () => "test-password"));
        var invite = Invite();
        h.Trunk.Deliver(invite);
        var d = await NextIncomingAsync(h);
        var accept = d.AcceptAsync(Sdp, default).AsTask();
        var ok = await NextAsync(h.Trunk);
        h.Trunk.Deliver(InDialog(invite, ok, "ACK", 102));
        await accept.WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
        await d.HangUpAsync(default);
        var bye = await NextAsync(h.Trunk);
        var challenge = SipBuild.Response(bye, 401);
        challenge.Headers.Add("WWW-Authenticate", hgw.Challenge(stale: false));
        h.Trunk.Deliver(challenge);
        var again = await NextAsync(h.Trunk);
        Assert.AreEqual((SipBuild.CSeq(bye).Number + 1, "BYE"), SipBuild.CSeq(again));
        Assert.AreEqual(SipDigestResult.Ok, hgw.Verify(again.Headers.Get("Authorization"), "BYE", user => user == "3" ? "test-password" : null));
    }
}

static class Extensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
