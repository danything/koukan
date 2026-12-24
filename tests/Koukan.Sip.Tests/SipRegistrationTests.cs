using System.Net;
using System.Text;

namespace Koukan.Sip.Tests;

/// <summary>HGW (偽物) への登録と、HGW への INVITE の認証</summary>
[TestClass]
public sealed class SipRegistrationTests
{
    public TestContext TestContext { get; set; } = null!;

    static readonly IPEndPoint HgwAddress = new(IPAddress.Parse("192.0.2.1"), 5060);

    /// <summary>テストの値のパスワード</summary>
    const string Password = "test-password";

    /// <summary>登録先 (HGW) の側のダイジェスト (問いを出し、答えを確かめる)</summary>
    static readonly SipDigest Hgw = new("hgw", TimeProvider.System);

    static readonly SipRegistrationTimers Fast = new(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600));

    sealed class Harness : IAsyncDisposable
    {
        public Harness() => Ua = new SipUserAgent([Udp], new SipRegistrar(new TestCredentials(), new SipBans(), "koukan", _ => false), SipTransactionTests.Slow);

        public FakeTransport Udp { get; } = new(SipTransportKind.Udp) { From = HgwAddress };

        public SipUserAgent Ua { get; }

        public string? CurrentPassword { get; set; } = Password;

        public SipAccount Account => new(HgwAddress, "3", () => CurrentPassword);

        public async ValueTask DisposeAsync() => await Ua.DisposeAsync();
    }

    static SipMessage Challenge(SipMessage request, int code = 401)
    {
        var r = SipBuild.Response(request, code);
        r.Headers.Add(code == 401 ? "WWW-Authenticate" : "Proxy-Authenticate", Hgw.Challenge(stale: false));
        return r;
    }

    static SipDigestResult Verify(SipMessage request, string header = "Authorization") =>
        Hgw.Verify(request.Headers.Get(header), request.Method!, user => user == "3" ? Password : null);

    static SipMessage Ok(SipMessage register, int expires)
    {
        var r = SipBuild.Response(register, 200);
        r.Headers.Add("Contact", $"{register.Headers.Get("Contact")};expires={expires}");
        return r;
    }

    async Task<SipMessage> NextRequestAsync(FakeTransport t, int ms = 3000)
    {
        while (true)
        {
            var m = await t.NextAsync(ms);
            if (m.IsRequest) return m;
        }
    }

    static async Task<SipMessage> NextFinalAsync(FakeTransport t)
    {
        while (true)
        {
            var m = await t.NextAsync();
            if (!m.IsRequest && m.StatusCode >= 200) return m;
        }
    }

    [TestMethod]
    public async Task 問いに答えて登録し期限の半分で登録し直し止めると消す()
    {
        await using var h = new Harness();
        var registration = h.Ua.Register(h.Account, Fast);
        var changes = new List<bool>();
        registration.Changed += (ok, _) => changes.Add(ok);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var run = registration.RunAsync(stop.Token);

        var first = await NextRequestAsync(h.Udp);
        Assert.AreEqual("REGISTER", first.Method);
        Assert.AreEqual("sip:192.0.2.1", first.RequestUri);
        Assert.AreEqual("<sip:3@192.0.2.1>", first.Headers.Get("To"));
        Assert.AreEqual("<sip:3@127.0.0.1:5070>", first.Headers.Get("Contact"));
        Assert.AreEqual("300", first.Headers.Get("Expires"));
        Assert.AreEqual(SipDigestResult.Missing, Verify(first));
        // HGW へは今までどおり (rport を付け、Supported と Allow は書かない)
        Assert.Contains(";rport", first.Headers.Get("Via")!);
        Assert.IsNull(first.Headers.Get("Supported"));
        Assert.IsNull(first.Headers.Get("Allow"));
        h.Udp.Deliver(Challenge(first));

        var authorized = await NextRequestAsync(h.Udp);
        Assert.AreEqual(SipDigestResult.Ok, Verify(authorized));
        Assert.AreEqual(first.Headers.Get("Call-ID"), authorized.Headers.Get("Call-ID"));
        Assert.AreEqual(SipBuild.CSeq(first).Number + 1, SipBuild.CSeq(authorized).Number);
        h.Udp.Deliver(Ok(authorized, 2));

        // 期限 2 秒の半分で登録し直す (同じ Call-ID、CSeq は次)
        var again = await NextRequestAsync(h.Udp);
        Assert.IsTrue(registration.Registered);
        Assert.AreEqual(first.Headers.Get("Call-ID"), again.Headers.Get("Call-ID"));
        Assert.AreEqual(SipBuild.CSeq(authorized).Number + 1, SipBuild.CSeq(again).Number);
        h.Udp.Deliver(Challenge(again));
        h.Udp.Deliver(Ok(await NextRequestAsync(h.Udp), 60));

        await stop.CancelAsync();
        var remove = await NextRequestAsync(h.Udp);
        Assert.AreEqual("0", remove.Headers.Get("Expires"));
        h.Udp.Deliver(Ok(remove, 0));
        await run;
        Assert.IsFalse(registration.Registered);
        Assert.AreSequenceEqual(new[] { true }, changes);
    }

    [TestMethod]
    public async Task 断られたらRetryAfterか倍にした待ち時間の後に登録し直す()
    {
        await using var h = new Harness();
        var registration = h.Ua.Register(h.Account, Fast);
        var reasons = new List<string>();
        registration.Changed += (_, reason) => reasons.Add(reason);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var run = registration.RunAsync(stop.Token);

        // Retry-After (1 秒) に従う
        var first = await NextRequestAsync(h.Udp);
        var busy = SipBuild.Response(first, 503);
        busy.Headers.Add("Retry-After", "1");
        h.Udp.Deliver(busy);
        Assert.IsNull(await h.Udp.NothingAsync(700));
        var second = await NextRequestAsync(h.Udp);

        // パスワードが違う (2 度目の問い) は答え直さず、待ってから (2 回目の失敗なので 600 ms) 登録し直す
        h.CurrentPassword = "wrong";
        h.Udp.Deliver(Challenge(second));
        var wrong = await NextRequestAsync(h.Udp);
        Assert.AreEqual(SipDigestResult.Failed, Verify(wrong));
        h.Udp.Deliver(Challenge(wrong));
        Assert.IsNull(await h.Udp.NothingAsync(400));
        var third = await NextRequestAsync(h.Udp);
        Assert.AreEqual("REGISTER", third.Method);
        Assert.IsFalse(registration.Registered);
        Assert.AreSequenceEqual(new[] { "503 Service Unavailable", "401 Unauthorized" }, reasons);

        await stop.CancelAsync();
        await run;
        // 登録できていないので消しには行かない
        Assert.IsNull(await h.Udp.NothingAsync());
    }

    [TestMethod]
    public async Task HGWへのINVITEは407に答えて送り直す()
    {
        await using var h = new Harness();
        const string sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n";
        var d = await h.Ua.InviteAsync(new SipInvite("sip:0312345678@192.0.2.1", new SipPeer(SipTransportKind.Udp, HgwAddress), "3", null, sdp, h.Account), default);
        var invite = await NextRequestAsync(h.Udp);
        h.Udp.Deliver(Challenge(invite, 407));
        // 407 への ACK と送り直す INVITE (どちらが先かは決まらない)
        SipMessage[] sent = [await NextRequestAsync(h.Udp), await NextRequestAsync(h.Udp)];
        Assert.AreEqual((1u, "ACK"), SipBuild.CSeq(sent.Single(m => m.Method == "ACK")));
        var again = sent.Single(m => m.Method == "INVITE");
        Assert.AreEqual(SipDigestResult.Ok, Verify(again, "Proxy-Authorization"));
        Assert.AreEqual(invite.Headers.Get("Call-ID"), again.Headers.Get("Call-ID"));
        Assert.AreEqual(invite.Headers.Get("From"), again.Headers.Get("From"));
        Assert.AreEqual((2u, "INVITE"), SipBuild.CSeq(again));
        Assert.AreEqual(sdp, Encoding.UTF8.GetString(again.Body.Span));

        var ok = SipBuild.Response(again, 200, "hgw1");
        ok.Headers.Add("Contact", "<sip:0312345678@192.0.2.1>");
        ok.Headers.Add("Content-Type", "application/sdp");
        ok.Body = Encoding.UTF8.GetBytes(sdp);
        h.Udp.Deliver(ok);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        Assert.IsInstanceOfType<SipAnswered>(await d.Events.ReadAsync(cts.Token));
        var ack2 = await NextRequestAsync(h.Udp);
        Assert.AreEqual((2u, "ACK"), SipBuild.CSeq(ack2));
        Assert.AreEqual(again.Headers.Get("Proxy-Authorization"), ack2.Headers.Get("Proxy-Authorization"));

        // BYE も同じ CSeq の数え方
        await d.HangUpAsync(default);
        var bye = await NextRequestAsync(h.Udp);
        Assert.AreEqual((3u, "BYE"), SipBuild.CSeq(bye));
        // BYE への 401 にも 1 回だけ答える (答えないと外線がつながったまま)
        h.Udp.Deliver(Challenge(bye));
        var byeAgain = await NextRequestAsync(h.Udp);
        Assert.AreEqual((4u, "BYE"), SipBuild.CSeq(byeAgain));
        Assert.AreEqual(SipDigestResult.Ok, Verify(byeAgain));
        h.Udp.Deliver(Challenge(byeAgain));
        Assert.IsNull(await h.Udp.NothingAsync(300));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "資格が無い")]
    [DataRow(true, DisplayName = "パスワードを読めない")]
    public async Task 答えられないINVITEの401は断られたとして終える(bool unreadable)
    {
        await using var h = new Harness();
        SipAccount? account = unreadable ? new(HgwAddress, "3", () => throw new InvalidOperationException("読めない")) : null;
        var d = await h.Ua.InviteAsync(new SipInvite("sip:0312345678@192.0.2.1", new SipPeer(SipTransportKind.Udp, HgwAddress), "3", null, "v=0\r\n", account), default);
        h.Udp.Deliver(Challenge(await NextRequestAsync(h.Udp)));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        Assert.AreEqual(new SipEnded(SipEndReason.Rejected, 401), await d.Events.ReadAsync(cts.Token));
    }

    [TestMethod]
    [DataRow("<sip:0312345678@192.0.2.1>", null, "0312345678", "Taro")]
    [DataRow("<sip:0312345678@192.0.2.1>", "id", "", null)]
    [DataRow("<sip:0312345678@192.0.2.1>", "header;user", "", null)]
    [DataRow("<sip:0312345678@192.0.2.1>", "none", "0312345678", "Taro")]
    [DataRow("\"Anonymous\" <sip:anonymous@anonymous.invalid>", null, "", null)]
    public async Task HGWからの着信の番号はPAssertedIdentityから取り非通知なら隠す(string from, string? privacy, string number, string? name)
    {
        await using var h = new Harness();
        var m = new SipMessage { Method = "INVITE", RequestUri = "sip:3@127.0.0.1:5070" };
        m.Headers.Add("Via", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKp1");
        m.Headers.Add("From", from + ";tag=h1");
        m.Headers.Add("To", "<sip:3@127.0.0.1>");
        if (privacy is not null) m.Headers.Add("Privacy", privacy);
        m.Headers.Add("P-Asserted-Identity", "\"Taro\" <tel:0312345678;phone-context=example>");
        m.Headers.Add("Contact", "<sip:hgw@192.0.2.1:5060>");
        m.Headers.Add("Call-ID", "pai-1");
        m.Headers.Add("CSeq", "1 INVITE");
        m.Headers.Add("Content-Type", "application/sdp");
        m.Body = "v=0\r\n"u8.ToArray();
        h.Udp.Deliver(m);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(3000);
        var d = await h.Ua.Incoming.ReadAsync(cts.Token);
        Assert.AreEqual(number, d.RemoteUser);
        Assert.AreEqual(name, d.RemoteDisplayName);
    }

    [TestMethod]
    public void qopの無い問いにはRFC2069の形で答える()
    {
        var value = SipDigestClient.Answer("Digest realm=\"r\", nonce=\"n\"", "REGISTER", "sip:h", "u", "p")!;
        var expected = SipDigest.Md5($"{SipDigest.Md5("u:r:p")}:n:{SipDigest.Md5("REGISTER:sip:h")}");
        Assert.Contains($"response=\"{expected}\"", value);
        Assert.DoesNotContain("qop", value);
        Assert.IsNull(SipDigestClient.Answer("Digest realm=\"r\", nonce=\"n\", algorithm=SHA-256", "REGISTER", "sip:h", "u", "p"));
        Assert.IsNull(SipDigestClient.Answer("Digest realm=\"r\", nonce=\"n\", qop=\"auth-int\"", "REGISTER", "sip:h", "u", "p"));
    }

    [TestMethod]
    public async Task 期限0の200とパスワードを読めないのは失敗として待ってから登録し直す()
    {
        await using var h = new Harness();
        var registration = h.Ua.Register(new SipAccount(HgwAddress, "3", () => throw new InvalidOperationException("読めない")), Fast);
        var reasons = new List<string>();
        registration.Changed += (_, reason) => reasons.Add(reason);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var run = registration.RunAsync(stop.Token);

        h.Udp.Deliver(Ok(await NextRequestAsync(h.Udp), 0));
        Assert.IsNull(await h.Udp.NothingAsync(200));
        h.Udp.Deliver(Challenge(await NextRequestAsync(h.Udp)));
        Assert.IsNull(await h.Udp.NothingAsync(400));
        Assert.AreEqual("REGISTER", (await NextRequestAsync(h.Udp)).Method);
        Assert.IsFalse(registration.Registered);
        Assert.AreSequenceEqual(new[] { "200 で期限が 0", "401 Unauthorized" }, reasons);

        await stop.CancelAsync();
        await run;
    }

    [TestMethod]
    public async Task RetryAfterが0でも決めた待ち時間は空け書き換えたContactの期限も読む()
    {
        await using var h = new Harness();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var run = h.Ua.Register(h.Account, Fast).RunAsync(stop.Token);

        var first = await NextRequestAsync(h.Udp);
        var busy = SipBuild.Response(first, 503);
        busy.Headers.Add("Retry-After", "0");
        h.Udp.Deliver(busy);
        // 指された時間は待つが、0 や 1 で送り続けない (RetryBase の 300 ms は空ける)
        Assert.IsNull(await h.Udp.NothingAsync(200));
        var second = await NextRequestAsync(h.Udp);

        // HGW が Contact に transport を足して返しても、その expires (2 秒) を使う
        var ok = SipBuild.Response(second, 200);
        ok.Headers.Add("Contact", "<sip:3@127.0.0.1:5070;transport=udp>;expires=2");
        h.Udp.Deliver(ok);
        Assert.IsNull(await h.Udp.NothingAsync(700));
        h.Udp.Deliver(Ok(await NextRequestAsync(h.Udp), 60));

        await stop.CancelAsync();
        h.Udp.Deliver(Ok(await NextRequestAsync(h.Udp), 0));
        await run;
    }

    [TestMethod]
    public async Task 送り直したINVITEは鳴っている間に切るとCANCELしまた問われたら断られたとする()
    {
        await using var h = new Harness();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(5000);
        async Task<SipMessage> ReauthorizedAsync(ISipDialog d)
        {
            h.Udp.Deliver(Challenge(await NextRequestAsync(h.Udp), 407));
            SipMessage[] sent = [await NextRequestAsync(h.Udp), await NextRequestAsync(h.Udp)];
            return sent.Single(m => m.Method == "INVITE");
        }

        var ringing = await h.Ua.InviteAsync(new SipInvite("sip:0312345678@192.0.2.1", h.Account.Peer, "3", null, "v=0\r\n", h.Account), default);
        var again = await ReauthorizedAsync(ringing);
        h.Udp.Deliver(SipBuild.Response(again, 180, "hgw1"));
        Assert.IsInstanceOfType<SipProvisional>(await ringing.Events.ReadAsync(cts.Token));
        await ringing.HangUpAsync(default);
        var cancel = await NextRequestAsync(h.Udp);
        Assert.AreEqual((2u, "CANCEL"), SipBuild.CSeq(cancel));
        Assert.AreEqual(SipBuild.TopVia(again).Params.Get("branch"), SipBuild.TopVia(cancel).Params.Get("branch"));
        h.Udp.Deliver(SipBuild.Response(cancel, 200));
        h.Udp.Deliver(SipBuild.Response(again, 487, "hgw1"));
        Assert.AreEqual(new SipEnded(SipEndReason.LocalHangUp), await ringing.Events.ReadAsync(cts.Token));
        Assert.AreEqual((2u, "ACK"), SipBuild.CSeq(await NextRequestAsync(h.Udp)));

        // 答えてもまた問われたら (パスワードが違う) 答え直さない
        var refused = await h.Ua.InviteAsync(new SipInvite("sip:0312345678@192.0.2.1", h.Account.Peer, "3", null, "v=0\r\n", h.Account), default);
        h.Udp.Deliver(Challenge(await ReauthorizedAsync(refused), 407));
        Assert.AreEqual(new SipEnded(SipEndReason.Rejected, 407), await refused.Events.ReadAsync(cts.Token));
    }

    [TestMethod]
    public async Task 網へはドメインで名乗りrportを付けず423で延ばしServiceRouteで発信する()
    {
        var udp = new FakeTransport(SipTransportKind.Udp) { From = HgwAddress };
        await using var ua = new SipUserAgent([udp], new SipRegistrar(new TestCredentials(), new SipBans(), "koukan", _ => false), SipTransactionTests.Slow) { Rport = false };
        // 網は問わないのでパスワードは無い。番号は架空
        var account = new SipAccount(HgwAddress, "0300000000", () => null, "example.ne.jp");
        var registration = ua.Register(account, Fast);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var run = registration.RunAsync(stop.Token);

        var first = await NextRequestAsync(udp);
        Assert.AreEqual("sip:example.ne.jp", first.RequestUri);
        Assert.AreEqual("<sip:0300000000@example.ne.jp>", first.Headers.Get("To"));
        Assert.StartsWith("<sip:0300000000@example.ne.jp>;tag=", first.Headers.Get("From")!);
        Assert.DoesNotContain("rport", first.Headers.Get("Via")!);
        Assert.AreEqual("path", first.Headers.Get("Supported"));
        var brief = SipBuild.Response(first, 423);
        brief.Headers.Add("Min-Expires", "7200");
        udp.Deliver(brief);

        var longer = await NextRequestAsync(udp);
        Assert.AreEqual("7200", longer.Headers.Get("Expires"));
        var ok = Ok(longer, 7200);
        ok.Headers.Add("Service-Route", "<sip:orig@192.0.2.1;lr>");
        // 網が別の番号だけを返したら、番号が違うと分かる
        ok.Headers.Add("P-Associated-URI", "<sip:0399999999@example.ne.jp>, <tel:+81399999998>");
        udp.Deliver(ok);
        await Until(() => registration.Registered);
        Assert.AreSequenceEqual(new[] { "<sip:orig@192.0.2.1;lr>" }, registration.ServiceRoute.ToArray());
        Assert.IsFalse(registration.OwnsNumber);

        // 着信は登録の Contact (sip:番号@127.0.0.1:5070) へのものだけ受ける
        foreach (var (uri, callId) in new[] { ("sip:0300000000@127.0.0.1:5071", "c1"), ("sip:0311111111@127.0.0.1:5070", "c2"), ("sip:0300000000@192.0.2.9", "c3") })
        {
            udp.Deliver(SipUserAgentTests.Invite(branch: "z9hG4bK" + callId, callId: callId, uri: uri));
            Assert.AreEqual(404, (await NextFinalAsync(udp)).StatusCode, uri);
        }
        udp.Deliver(SipUserAgentTests.Invite(callId: "c4", uri: "sip:0300000000@127.0.0.1:5070"));
        Assert.AreEqual("c4", (await ua.Incoming.ReadAsync(TestContext.CancellationToken)).CallId);

        await ua.InviteAsync(new SipInvite("sip:0311112222@example.ne.jp", account.Peer, account.User, null, "v=0\r\n", account, registration.ServiceRoute), default);
        var invite = await NextRequestAsync(udp);
        Assert.AreEqual("<sip:orig@192.0.2.1;lr>", invite.Headers.Get("Route"));
        Assert.StartsWith("<sip:0300000000@example.ne.jp>;tag=", invite.Headers.Get("From")!);
        Assert.DoesNotContain("rport", invite.Headers.Get("Via")!);
        await stop.CancelAsync();
        await run;
    }

    async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20, TestContext.CancellationToken);
        Assert.IsTrue(done());
    }
}
