using System.Text;

namespace Koukan.Sip.Tests;

/// <summary>信頼できる 1xx (RFC 3262) と、出る前の UPDATE (RFC 3311)。ひかり電話の網へかけるとき</summary>
[TestClass]
public sealed class SipPrackTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.10\r\ns=-\r\nc=IN IP4 192.0.2.10\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n";

    static async Task<SipMessage> NextAsync(FakeTransport t, Func<SipMessage, bool> match)
    {
        while (true)
        {
            var m = await t.NextAsync();
            if (match(m)) return m;
        }
    }

    async Task<SipDialogEvent> NextEventAsync(ISipDialog d)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        return await d.Events.ReadAsync(cts.Token);
    }

    static SipMessage WithSdp(SipMessage m)
    {
        m.Headers.Add("Content-Type", "application/sdp");
        m.Body = Encoding.UTF8.GetBytes(Sdp);
        return m;
    }

    [TestMethod]
    public async Task 網の信頼できる183にPRACKを返し出る前のUPDATEに答える()
    {
        var line = new FakeTransport(SipTransportKind.Udp);
        await using var ua = new SipUserAgent([line], new SipRegistrar(new TestCredentials(), new SipBans(), "koukan", _ => false), SipTransactionTests.Slow)
        {
            SessionTimers = true,
            Prack = true,
        };
        var d = await ua.InviteAsync(new SipInvite("sip:0311112222@example.ne.jp", line.Peer, "0300000000", null, Sdp), default);
        var invite = await NextAsync(line, m => m.Method == "INVITE");
        Assert.AreEqual("timer, 100rel", invite.Headers.Get("Supported"));
        Assert.EndsWith(", PRACK", invite.Headers.Get("Allow")!);

        // 信頼できる 183 には、その Contact へ Record-Route を通して PRACK を返す
        var progress = WithSdp(SipBuild.Response(invite, 183, "ngn1"));
        progress.Headers.Add("Require", "100rel");
        progress.Headers.Add("RSeq", "7");
        progress.Headers.Add("Contact", "<sip:192.0.2.1:5060>");
        progress.Headers.Add("Record-Route", "<sip:p1.example.ne.jp;lr>");
        line.Deliver(progress);
        var prack = await NextAsync(line, m => m.Method == "PRACK");
        Assert.AreEqual("sip:192.0.2.1:5060", prack.RequestUri);
        Assert.AreEqual("<sip:p1.example.ne.jp;lr>", prack.Headers.Get("Route"));
        Assert.AreEqual("7 1 INVITE", prack.Headers.Get("RAck"));
        Assert.AreEqual(progress.Headers.Get("To"), prack.Headers.Get("To"));
        Assert.AreEqual(new SipProvisional(183, Sdp), await NextEventAsync(d));
        line.Deliver(SipBuild.Response(prack, 200));
        // 再送には PRACK を返し直さず、知らせもしない
        line.Deliver(progress);
        Assert.IsNull(await line.NothingAsync());

        // 出る前の UPDATE (網のトーキ) に答える。2xx にタイマのヘッダーを書く (付表 ii-12)
        var update = WithSdp(new SipMessage { Method = "UPDATE", RequestUri = "sip:0300000000@127.0.0.1:5070" });
        update.Headers.Add("Via", $"SIP/2.0/UDP 192.0.2.10:5060;branch={SipBuild.NewBranch()}");
        update.Headers.Add("From", progress.Headers.Get("To")!);
        update.Headers.Add("To", invite.Headers.Get("From")!);
        update.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
        update.Headers.Add("CSeq", "1 UPDATE");
        update.Headers.Add("Contact", "<sip:192.0.2.1:5060>");
        update.Headers.Add("Supported", "timer");
        line.Deliver(update);
        Assert.AreEqual(new SipReoffered(Sdp), await NextEventAsync(d));
        await d.AnswerReofferAsync(Sdp, default);
        var updated = await NextAsync(line, m => !m.IsRequest && SipBuild.CSeq(m).Method == "UPDATE");
        Assert.AreEqual(200, updated.StatusCode);
        Assert.AreEqual("timer", updated.Headers.Get("Require"));

        // 後の 1xx が最初の SDP を繰り返しても、UPDATE で替えた行き先を戻さない (SDP を渡さない)
        var ringing = WithSdp(SipBuild.Response(invite, 180, "ngn1"));
        ringing.Headers.Add("Require", "100rel");
        ringing.Headers.Add("RSeq", "8");
        ringing.Headers.Add("Contact", "<sip:192.0.2.1:5060>");
        line.Deliver(ringing);
        Assert.AreEqual("8 1 INVITE", (await NextAsync(line, m => m.Method == "PRACK")).Headers.Get("RAck"));
        Assert.AreEqual(new SipProvisional(180, null), await NextEventAsync(d));

        // 答えは 183 で済んだので、2xx の SDP は見ない
        var ok = SipBuild.Response(invite, 200, "ngn1");
        ok.Headers.Add("Contact", "<sip:192.0.2.1:5060>");
        line.Deliver(ok);
        Assert.AreEqual(new SipAnswered("", Early: true), await NextEventAsync(d));
        Assert.AreEqual("ACK", (await NextAsync(line, m => m.IsRequest)).Method);
        await d.HangUpAsync(default);
    }

    [TestMethod]
    public async Task 内線への発信とPRACKを使わないUAは100relを書かない()
    {
        var line = new FakeTransport(SipTransportKind.Udp);
        await using var ua = new SipUserAgent([line], new SipRegistrar(new TestCredentials(), new SipBans(), "koukan", _ => false), SipTransactionTests.Slow);
        var d = await ua.InviteAsync(new SipInvite("sip:0311112222@192.0.2.1", line.Peer, "3", null, Sdp), default);
        var invite = await NextAsync(line, m => m.Method == "INVITE");
        Assert.IsNull(invite.Headers.Get("Supported"));
        Assert.DoesNotContain("PRACK", invite.Headers.Get("Allow")!);
        // 信頼できる 1xx を求められても PRACK は返さない (HGW は求めない)
        var progress = SipBuild.Response(invite, 180, "hgw1");
        progress.Headers.Add("Require", "100rel");
        progress.Headers.Add("RSeq", "1");
        line.Deliver(progress);
        Assert.AreEqual(new SipProvisional(180, null), await NextEventAsync(d));
        Assert.IsNull(await line.NothingAsync());
        await d.HangUpAsync(default);
    }
}
