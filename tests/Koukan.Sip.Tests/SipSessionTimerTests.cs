using System.Text;

namespace Koukan.Sip.Tests;

/// <summary>セッションタイマ (RFC 4028)。1 秒を 1 ms に縮めて、1800 秒の間隔を 1.8 秒で回す</summary>
[TestClass]
public sealed class SipSessionTimerTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.10\r\ns=-\r\nc=IN IP4 192.0.2.10\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n";

    sealed class Harness : IAsyncDisposable
    {
        public Harness() => Ua = new SipUserAgent([Line], new SipRegistrar(new TestCredentials(), new SipBans(), "koukan", _ => false), SipTransactionTests.Slow)
        {
            SessionTimers = true,
            SessionTimerUnit = TimeSpan.FromMilliseconds(1),
        };

        public FakeTransport Line { get; } = new(SipTransportKind.Udp);

        public SipUserAgent Ua { get; }

        public async ValueTask DisposeAsync() => await Ua.DisposeAsync();
    }

    static SipMessage Invite(string? sessionExpires)
    {
        var m = new SipMessage { Method = "INVITE", RequestUri = "sip:0300000000@127.0.0.1:5070" };
        m.Headers.Add("Via", $"SIP/2.0/UDP 192.0.2.10:5060;branch={SipBuild.NewBranch()}");
        m.Headers.Add("From", "<sip:0311112222@example.ne.jp>;tag=n1");
        m.Headers.Add("To", "<sip:0300000000@example.ne.jp>");
        m.Headers.Add("Contact", "<sip:192.0.2.10:5060>");
        m.Headers.Add("Call-ID", SipBuild.NewCallId());
        m.Headers.Add("CSeq", "1 INVITE");
        m.Headers.Add("Supported", "timer");
        if (sessionExpires is not null) m.Headers.Add("Session-Expires", sessionExpires);
        m.Headers.Add("Content-Type", "application/sdp");
        m.Body = Encoding.UTF8.GetBytes(Sdp);
        return m;
    }

    static SipMessage InDialog(SipMessage invite, SipMessage ok, string method, uint cseq)
    {
        var m = new SipMessage { Method = method, RequestUri = SipSyntax.ParseNameAddr(ok.Headers.Get("Contact")!)!.Uri };
        m.Headers.Add("Via", $"SIP/2.0/UDP 192.0.2.10:5060;branch={SipBuild.NewBranch()}");
        m.Headers.Add("From", invite.Headers.Get("From")!);
        m.Headers.Add("To", ok.Headers.Get("To")!);
        m.Headers.Add("Call-ID", invite.Headers.Get("Call-ID")!);
        m.Headers.Add("CSeq", $"{cseq} {method}");
        return m;
    }

    /// <summary>着信に出て、200 を返す (ACK も届ける)</summary>
    async Task<(ISipDialog Dialog, SipMessage Invite, SipMessage Ok)> AnswerAsync(Harness h, string? sessionExpires)
    {
        var invite = Invite(sessionExpires);
        h.Line.Deliver(invite);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        var d = await h.Ua.Incoming.ReadAsync(cts.Token);
        var accept = d.AcceptAsync(Sdp, cts.Token).AsTask();
        var ok = await NextAsync(h, m => m.StatusCode == 200);
        h.Line.Deliver(InDialog(invite, ok, "ACK", 1));
        await accept;
        return (d, invite, ok);
    }

    async Task<SipMessage> NextAsync(Harness h, Func<SipMessage, bool> match, int ms = 3000)
    {
        while (true)
        {
            var m = await h.Line.NextAsync(ms);
            if (match(m)) return m;
        }
    }

    [TestMethod]
    public async Task 網がrefresherをこちらにしたら半分でUPDATEを送る()
    {
        await using var h = new Harness();
        var (d, _, ok) = await AnswerAsync(h, "1800;refresher=uas");
        Assert.AreEqual("1800;refresher=uas", ok.Headers.Get("Session-Expires"));
        Assert.AreEqual("timer", ok.Headers.Get("Require"));

        var update = await NextAsync(h, m => m.Method == "UPDATE");
        Assert.AreEqual("1800;refresher=uac", update.Headers.Get("Session-Expires"));
        Assert.AreEqual("timer", update.Headers.Get("Supported"));
        Assert.IsTrue(update.Body.IsEmpty);
        // 短すぎると言われたら Min-SE で送り直す
        var brief = SipBuild.Response(update, 422);
        brief.Headers.Add("Min-SE", "3600");
        h.Line.Deliver(brief);
        update = await NextAsync(h, m => m.Method == "UPDATE");
        Assert.AreEqual("3600;refresher=uac", update.Headers.Get("Session-Expires"));
        Assert.AreEqual("3600", update.Headers.Get("Min-SE"));
        var updated = SipBuild.Response(update, 200);
        updated.Headers.Add("Session-Expires", "1800;refresher=uac");
        h.Line.Deliver(updated);
        // 更新できたので、また半分で送る
        Assert.AreEqual("UPDATE", (await NextAsync(h, m => m.Method == "UPDATE")).Method);
        await d.HangUpAsync(default);
    }

    [TestMethod]
    public async Task 網が更新しなければ期限の前にBYEで切り更新が来れば延ばす()
    {
        await using var h = new Harness();
        var (d, invite, ok) = await AnswerAsync(h, null);
        // refresher を書いていなければ網 (uac) にする
        Assert.AreEqual("1800;refresher=uac", ok.Headers.Get("Session-Expires"));

        // 1.2 秒 (1200 秒) で SDP の無い UPDATE が来れば、そこから数え直す
        await Task.Delay(1200, TestContext.CancellationToken);
        var update = InDialog(invite, ok, "UPDATE", 2);
        update.Headers.Add("Supported", "timer");
        update.Headers.Add("Session-Expires", "1800;refresher=uac");
        update.Headers.Add("Contact", "<sip:192.0.2.10:5060>");
        h.Line.Deliver(update);
        var updated = await NextAsync(h, m => m.StatusCode == 200 && SipBuild.CSeq(m).Method == "UPDATE");
        Assert.AreEqual("1800;refresher=uac", updated.Headers.Get("Session-Expires"));
        Assert.IsNull(await h.Line.NothingAsync(1000), "延ばした後の 1768 ms より前に BYE を送った");

        var bye = await NextAsync(h, m => m.Method == "BYE");
        Assert.AreEqual(invite.Headers.Get("Call-ID"), bye.Headers.Get("Call-ID"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        Assert.AreEqual(new SipEnded(SipEndReason.Failed), await d.Events.ReadAsync(cts.Token));
    }

    [TestMethod]
    public async Task 短すぎる間隔は422で断る()
    {
        await using var h = new Harness();
        h.Line.Deliver(Invite("60"));
        var refused = await NextAsync(h, m => m.StatusCode >= 200);
        Assert.AreEqual(422, refused.StatusCode);
        Assert.AreEqual("90", refused.Headers.Get("Min-SE"));
    }

    [TestMethod]
    public async Task 発信のINVITEにtimerを書き2xxのrefresherに従う()
    {
        await using var h = new Harness();
        var d = await h.Ua.InviteAsync(new SipInvite("sip:0311112222@example.ne.jp", FakeTransport.Phone, "0300000000", null, Sdp), default);
        var invite = await NextAsync(h, m => m.Method == "INVITE");
        Assert.AreEqual("timer", invite.Headers.Get("Supported"));
        Assert.AreEqual("1800", invite.Headers.Get("Session-Expires"));
        var ok = SipBuild.Response(invite, 200, "n2");
        ok.Headers.Add("Contact", "<sip:192.0.2.10:5060>");
        ok.Headers.Add("Require", "timer");
        ok.Headers.Add("Session-Expires", "1800;refresher=uac");
        ok.Headers.Add("Content-Type", "application/sdp");
        ok.Body = Encoding.UTF8.GetBytes(Sdp);
        h.Line.Deliver(ok);
        // こちら (uac) が更新する
        var update = await NextAsync(h, m => m.Method == "UPDATE");
        Assert.AreEqual("1800;refresher=uac", update.Headers.Get("Session-Expires"));
        // 相手が無くしていれば (481) 切る
        h.Line.Deliver(SipBuild.Response(update, 481));
        Assert.AreEqual("BYE", (await NextAsync(h, m => m.Method == "BYE")).Method);
        await d.DisposeAsync();
    }
}
