using System.Threading.Channels;

namespace Koukan.Sip.Tests;

[TestClass]
public sealed class SipTransactionTests
{
    /// <summary>T1 を縮める (64*T1 = 1.28 秒)</summary>
    public TestContext TestContext { get; set; } = null!;

    internal static readonly SipTimers Fast = new(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(50));

    /// <summary>64*T1 (12.8 秒) の間に CI が遅れても切れない</summary>
    internal static readonly SipTimers Slow = new(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(500));

    sealed class User : ISipTransactionUser
    {
        public Channel<SipServerTransaction> Requests { get; } = Channel.CreateUnbounded<SipServerTransaction>();

        public Channel<SipReceived> Acks { get; } = Channel.CreateUnbounded<SipReceived>();

        public Channel<SipReceived> Strays { get; } = Channel.CreateUnbounded<SipReceived>();

        public void OnRequest(SipServerTransaction tx) => Requests.Writer.TryWrite(tx);

        public void OnAck(SipReceived ack) => Acks.Writer.TryWrite(ack);

        public void OnStrayResponse(SipReceived response) => Strays.Writer.TryWrite(response);
    }

    static string Request(string method, string branch, string cseqMethod = "", string toTag = "") => $"""
        {method} sip:201@127.0.0.1 SIP/2.0
        Via: SIP/2.0/UDP 192.0.2.10:5060;branch={branch}
        From: <sip:0312345678@192.0.2.10>;tag=f1
        To: <sip:201@127.0.0.1>{toTag}
        Call-ID: call-1
        CSeq: 1 {(cseqMethod == "" ? method : cseqMethod)}
        Max-Forwards: 70
        Content-Length: 0


        """;

    static async Task<T> Read<T>(Channel<T> channel)
    {
        using var cts = new CancellationTokenSource(3000);
        return await channel.Reader.ReadAsync(cts.Token);
    }

    static (SipTransactionLayer, FakeTransport, User) Start(SipTransportKind kind = SipTransportKind.Udp, SipTimers? timers = null)
    {
        var transport = new FakeTransport(kind);
        var layer = new SipTransactionLayer([transport], timers ?? Fast);
        var user = new User();
        layer.Start(user);
        return (layer, transport, user);
    }

    [TestMethod]
    public async Task INVITE_にはすぐ100を返し再送は上へ渡さない()
    {
        var (layer, t, user) = Start();
        await using var owned = layer;
        t.Deliver(Request("INVITE", "z9hG4bK1"));
        var tx = await Read(user.Requests);
        Assert.AreEqual(100, (await t.NextAsync()).StatusCode);
        t.Deliver(Request("INVITE", "z9hG4bK1"));
        Assert.AreEqual(100, (await t.NextAsync()).StatusCode);
        Assert.IsFalse(user.Requests.Reader.TryRead(out _));
        // CANCEL は別のトランザクションで、同じ branch の INVITE を探せる
        t.Deliver(Request("CANCEL", "z9hG4bK1"));
        var cancel = await Read(user.Requests);
        Assert.AreSame(tx, layer.FindInvite(cancel.Request));
    }

    [TestMethod]
    public async Task 断りの応答はACKまで再送しACKは上へ渡さない()
    {
        var (layer, t, user) = Start(timers: Slow);
        await using var owned = layer;
        t.Deliver(Request("INVITE", "z9hG4bK2"));
        var tx = await Read(user.Requests);
        await t.NextAsync();
        await tx.RespondAsync(SipBuild.Response(tx.Request, 486, "t1"), default);
        Assert.AreEqual(486, (await t.NextAsync()).StatusCode);
        // タイマー G
        Assert.AreEqual(486, (await t.NextAsync(500)).StatusCode);
        t.Deliver(Request("ACK", "z9hG4bK2", toTag: ";tag=t1"));
        // 届く前に出た再送を読み捨ててから、止まったことを見る
        while (await t.NothingAsync(150) is not null) { }
        // T2 より長く待っても再送が無い
        Assert.IsNull(await t.NothingAsync(1000));
        Assert.IsFalse(user.Acks.Reader.TryRead(out _));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await tx.RespondAsync(SipBuild.Response(tx.Request, 200), default));
    }

    [TestMethod]
    public async Task 二百の後のINVITEの再送は吸いACKは上へ渡す()
    {
        var (layer, t, user) = Start(timers: Slow);
        await using var owned = layer;
        t.Deliver(Request("INVITE", "z9hG4bK3"));
        var tx = await Read(user.Requests);
        await t.NextAsync();
        await tx.RespondAsync(SipBuild.Response(tx.Request, 200, "t1"), default);
        Assert.AreEqual(200, (await t.NextAsync()).StatusCode);
        t.Deliver(Request("INVITE", "z9hG4bK3"));
        Assert.IsNull(await t.NothingAsync());
        Assert.IsFalse(user.Requests.Reader.TryRead(out _));
        // 2xx への ACK は別の branch で、ダイアログ (UA) へ行く
        t.Deliver(Request("ACK", "z9hG4bK4", toTag: ";tag=t1"));
        Assert.AreEqual("ACK", (await Read(user.Acks)).Message.Method);
        // INVITE と同じ branch の ACK (規格に沿わない機器) も UA へ
        t.Deliver(Request("ACK", "z9hG4bK3", toTag: ";tag=t1"));
        Assert.AreEqual("ACK", (await Read(user.Acks)).Message.Method);
    }

    [TestMethod]
    public async Task 上が投げても受け取りを続け終わったトランザクションは消える()
    {
        var transport = new FakeTransport();
        await using var layer = new SipTransactionLayer([transport], Fast);
        var errors = Channel.CreateUnbounded<Exception>();
        layer.Error += e => errors.Writer.TryWrite(e);
        var user = new User();
        var throwOnce = true;
        layer.Start(new Throwing(user, () => throwOnce && !(throwOnce = false)));
        transport.Deliver(Request("OPTIONS", "z9hG4bK6"));
        Assert.IsInstanceOfType<InvalidOperationException>(await Read(errors));
        transport.Deliver(Request("OPTIONS", "z9hG4bK7"));
        var tx = await Read(user.Requests);
        await tx.RespondAsync(SipBuild.Response(tx.Request, 200), default);
        // 投げた 1 つ目には 500 を返し、どちらもタイマー J (64*T1) の後に消える
        for (var i = 0; i < 100 && layer.Count > 0; i++) await Task.Delay(100, TestContext.CancellationToken);
        Assert.AreEqual(0, layer.Count);
    }

    sealed class Throwing(User inner, Func<bool> shouldThrow) : ISipTransactionUser
    {
        public void OnRequest(SipServerTransaction tx)
        {
            if (shouldThrow()) throw new InvalidOperationException("壊れた UA");
            inner.OnRequest(tx);
        }

        public void OnAck(SipReceived ack) => inner.OnAck(ack);

        public void OnStrayResponse(SipReceived response) => inner.OnStrayResponse(response);
    }

    [TestMethod]
    public async Task INVITE_以外の最終の応答は再送が来たら返し直す()
    {
        var (layer, t, user) = Start();
        await using var owned = layer;
        t.Deliver(Request("OPTIONS", "z9hG4bK5"));
        var tx = await Read(user.Requests);
        await tx.RespondAsync(SipBuild.Response(tx.Request, 200), default);
        Assert.AreEqual(200, (await t.NextAsync()).StatusCode);
        t.Deliver(Request("OPTIONS", "z9hG4bK5"));
        Assert.AreEqual(200, (await t.NextAsync()).StatusCode);
        Assert.IsFalse(user.Requests.Reader.TryRead(out _));
    }

    static SipMessage Outgoing(string method)
    {
        var m = new SipMessage { Method = method, RequestUri = "sip:201@192.0.2.10" };
        m.Headers.Add("Via", $"SIP/2.0/UDP 127.0.0.1:5070;branch={SipBuild.NewBranch()}");
        m.Headers.Add("From", "<sip:koukan@127.0.0.1>;tag=k1");
        m.Headers.Add("To", "<sip:201@192.0.2.10>");
        m.Headers.Add("Call-ID", "out-1");
        m.Headers.Add("CSeq", $"1 {method}");
        return m;
    }

    [TestMethod]
    public async Task 送った_INVITE_は1xxまで再送し断られたらACKを返す()
    {
        var (layer, t, _) = Start();
        await using var owned = layer;
        var responses = Channel.CreateUnbounded<SipMessage>();
        var invite = Outgoing("INVITE");
        layer.Send(invite, t.Peer, r => responses.Writer.TryWrite(r.Message), () => responses.Writer.TryComplete());
        Assert.AreEqual("INVITE", (await t.NextAsync()).Method);
        // タイマー A
        Assert.AreEqual("INVITE", (await t.NextAsync(500)).Method);
        var ringing = SipBuild.Response(invite, 180, "p1");
        t.Deliver(ringing);
        Assert.AreEqual(180, (await Read(responses)).StatusCode);
        while (await t.NothingAsync(150) is not null) { }
        var busy = SipBuild.Response(invite, 486, "p1");
        t.Deliver(busy);
        Assert.AreEqual(486, (await Read(responses)).StatusCode);
        var ack = await t.NextAsync();
        Assert.AreEqual("ACK", ack.Method);
        Assert.AreEqual(SipBuild.TopVia(invite).Branch, SipBuild.TopVia(ack).Branch);
        Assert.AreEqual("p1", SipSyntax.ParseNameAddr(ack.Headers.Get("To")!)!.Tag);
        // 486 の再送には ACK だけ返し、上へは渡さない
        t.Deliver(busy);
        Assert.AreEqual("ACK", (await t.NextAsync()).Method);
        Assert.IsFalse(responses.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task 応答が来なければタイマーBで失敗にする()
    {
        var (layer, t, _) = Start();
        await using var owned = layer;
        var failed = new TaskCompletionSource();
        layer.Send(Outgoing("INVITE"), t.Peer, _ => { }, failed.SetResult);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.AreEqual(0, layer.Count);
    }

    [TestMethod]
    public async Task TLS_では再送せず二百の再送も上へ渡す()
    {
        var (layer, t, user) = Start(SipTransportKind.Tls, Slow);
        await using var owned = layer;
        var responses = Channel.CreateUnbounded<SipMessage>();
        var invite = Outgoing("INVITE");
        layer.Send(invite, t.Peer, r => responses.Writer.TryWrite(r.Message), () => { });
        await t.NextAsync();
        Assert.IsNull(await t.NothingAsync(300));
        var ok = SipBuild.Response(invite, 200, "p1");
        t.Deliver(ok);
        t.Deliver(ok);
        Assert.AreEqual(200, (await Read(responses)).StatusCode);
        Assert.AreEqual(200, (await Read(responses)).StatusCode);
        // 2xx への ACK は UA が送るので、トランザクションは送らない
        Assert.IsNull(await t.NothingAsync());
        // 知らない応答は上へ
        t.Deliver(SipBuild.Response(Outgoing("BYE"), 200));
        Assert.AreEqual("out-1", (await Read(user.Strays)).Message.Headers.Get("Call-ID"));
    }

    [TestMethod]
    public async Task 答えない_INVITE_以外は64T1で消える()
    {
        var (layer, t, user) = Start();
        await using var owned = layer;
        t.Deliver(Request("OPTIONS", "z9hG4bK9"));
        await Read(user.Requests);
        while (layer.Count > 0) await Task.Delay(50, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task やめた_INVITE_に遅れた断りはACKだけ返し二百は上へ渡す()
    {
        var (layer, t, _) = Start(timers: Slow);
        await using var owned = layer;
        var responses = Channel.CreateUnbounded<SipMessage>();
        var failed = false;
        var invite = Outgoing("INVITE");
        var tx = layer.Send(invite, t.Peer, r => responses.Writer.TryWrite(r.Message), () => failed = true);
        await t.NextAsync();
        t.Deliver(SipBuild.Response(invite, 180, "p1"));
        await Read(responses);
        tx.Abandon();
        t.Deliver(SipBuild.Response(invite, 487, "p1"));
        Assert.AreEqual("ACK", (await t.NextAsync()).Method);
        t.Deliver(SipBuild.Response(invite, 200, "p2"));
        Assert.AreEqual("p2", SipSyntax.ParseNameAddr((await Read(responses)).Headers.Get("To")!)!.Tag);
        Assert.IsFalse(responses.Reader.TryRead(out _));
        Assert.IsFalse(failed);
    }

    [TestMethod]
    public async Task TLS_の断ったINVITEで埋まってもトランクの着信は受ける()
    {
        var tls = new FakeTransport(SipTransportKind.Tls);
        var udp = new FakeTransport();
        await using var layer = new SipTransactionLayer([tls, udp], Slow);
        var user = new User();
        layer.Start(user);
        // 表 (1000) を、ACK を待つ (タイマー H は 64*T1) 断りで埋める
        for (var i = 0; i < 1000; i++)
        {
            tls.Deliver(Request("INVITE", $"z9hG4bKfill{i}"));
            var tx = await Read(user.Requests);
            await tx.RespondAsync(SipBuild.Response(tx.Request, 407), default);
        }
        udp.Deliver(Request("INVITE", "z9hG4bKtrunk"));
        Assert.AreEqual("z9hG4bKtrunk", SipBuild.TopVia((await Read(user.Requests)).Request).Branch);
        Assert.AreEqual(100, (await udp.NextAsync()).StatusCode);
        // 空けたものへ遅れて届いた ACK は UA へ (どのダイアログにも当たらない)
        tls.Deliver(Request("ACK", "z9hG4bKfill0", toTag: ";tag=x"));
        Assert.AreEqual("ACK", (await Read(user.Acks)).Message.Method);
    }

    [TestMethod]
    public async Task magic_cookieの無い要求は捨てる()
    {
        var (layer, t, user) = Start();
        await using var owned = layer;
        t.Deliver(Request("OPTIONS", "old1"));
        Assert.IsNull(await t.NothingAsync());
        Assert.IsFalse(user.Requests.Reader.TryRead(out _));
    }
}
