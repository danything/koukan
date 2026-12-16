using System.Net;
using System.Threading.Channels;

namespace Koukan.Sip.Tests;

[TestClass]
public sealed class SipRegistrarTests
{
    sealed class Harness : ISipTransactionUser, IAsyncDisposable
    {
        public Harness(SipBans? bans = null)
        {
            Bans = bans ?? new SipBans(Time);
            Registrar = new SipRegistrar(Credentials, Bans, "koukan", _ => false, Time);
            Layer = new SipTransactionLayer([Transport], SipTransactionTests.Fast);
            Layer.Start(this);
        }

        public ManualTime Time { get; } = new();

        public TestCredentials Credentials { get; } = new();

        public SipBans Bans { get; }

        public FakeTransport Transport { get; } = new(SipTransportKind.Tls) { Certificate = TestCerts.Shared.Phone201 };

        public SipRegistrar Registrar { get; }

        public SipTransactionLayer Layer { get; }

        public void OnRequest(SipServerTransaction tx) => _ = Registrar.HandleAsync(tx, default).AsTask();

        public void OnAck(SipReceived ack) { }

        public void OnStrayResponse(SipReceived response) { }

        int cseq;

        /// <summary>REGISTER を送り、応答を返す</summary>
        public async Task<SipMessage> RegisterAsync(string contact, string? authorization = null, string? expires = null, string user = "201")
        {
            var m = new SipMessage { Method = "REGISTER", RequestUri = "sip:koukan.test" };
            m.Headers.Add("Via", $"SIP/2.0/TLS 10.0.0.2:50000;branch={SipBuild.NewBranch()}");
            m.Headers.Add("From", $"<sip:{user}@koukan.test>;tag=r1");
            m.Headers.Add("To", $"<sip:{user}@koukan.test>");
            m.Headers.Add("Call-ID", "reg-1");
            m.Headers.Add("CSeq", $"{++cseq} REGISTER");
            m.Headers.Add("Contact", contact);
            if (expires is not null) m.Headers.Add("Expires", expires);
            if (authorization is not null) m.Headers.Add("Authorization", authorization);
            Transport.Deliver(m);
            return await Transport.NextAsync();
        }

        /// <summary>問いを受けてから答える</summary>
        public async Task<SipMessage> RegisterWithAuthAsync(string contact, string password = "pw-201", string? expires = null, string user = "201")
        {
            var challenge = await RegisterAsync(contact, expires: expires, user: user);
            Assert.AreEqual(401, challenge.StatusCode);
            var auth = DigestClient.Answer(challenge.Headers.Get("WWW-Authenticate")!, user, password, "REGISTER", "sip:koukan.test");
            return await RegisterAsync(contact, auth, expires, user);
        }

        public ValueTask DisposeAsync() => Layer.DisposeAsync();
    }

    const string Contact = "<sip:201@10.0.0.2:50000;transport=tls>";

    [TestMethod]
    public async Task 問いに正しく答えると登録しつながりを覚える()
    {
        await using var h = new Harness();
        var ok = await h.RegisterWithAuthAsync(Contact + ";expires=600");
        Assert.AreEqual(200, ok.StatusCode);
        Assert.AreEqual("<sip:201@10.0.0.2:50000;transport=tls>;expires=600", ok.Headers.Get("Contact"));
        var contact = h.Registrar.Lookup("201").Single();
        Assert.AreEqual("sip:201@10.0.0.2:50000;transport=tls", contact.Uri);
        Assert.AreEqual("c1", contact.Peer.ConnectionId);
        Assert.IsEmpty(h.Registrar.Lookup("202"));
        // 期限が切れたら出さない
        h.Time.Now += TimeSpan.FromSeconds(601);
        Assert.IsEmpty(h.Registrar.Lookup("201"));
    }

    [TestMethod]
    public async Task つながりが切れたら登録を消す()
    {
        await using var h = new Harness();
        await h.RegisterWithAuthAsync(Contact);
        Assert.HasCount(1, h.Registrar.Lookup("201"));
        h.Registrar.ForgetConnection("c1");
        Assert.IsEmpty(h.Registrar.Lookup("201"));
        // 切れたのと行き違って届いた REGISTER では登録しない
        Assert.AreEqual(200, (await h.RegisterWithAuthAsync(Contact)).StatusCode);
        Assert.IsEmpty(h.Registrar.Lookup("201"));
    }

    [TestMethod]
    public async Task 別のrealmへの答えは数えずに問い直す()
    {
        await using var h = new Harness(new SipBans(TimeProvider.System, maxFailures: 1));
        var challenge = await h.RegisterAsync(Contact);
        var auth = DigestClient.Answer(challenge.Headers.Get("WWW-Authenticate")!.Replace("\"koukan\"", "\"other\"", StringComparison.Ordinal), "201", "pw-201", "REGISTER", "sip:koukan.test");
        Assert.AreEqual(401, (await h.RegisterAsync(Contact, auth)).StatusCode);
        Assert.IsFalse(h.Bans.IsBanned(TestCerts.Shared.Phone201));
    }

    [TestMethod]
    public async Task 外した端末へは期限の前でも送らない()
    {
        await using var h = new Harness();
        await h.RegisterWithAuthAsync(Contact);
        h.Credentials.Removed.Add(TestCerts.Shared.Phone201.Thumbprint);
        Assert.IsEmpty(h.Registrar.Lookup("201"));
    }

    [TestMethod]
    public async Task 期限0と星印で消す()
    {
        await using var h = new Harness();
        await h.RegisterWithAuthAsync(Contact);
        await h.RegisterWithAuthAsync("<sip:201@10.0.0.3:50001;transport=tls>");
        Assert.HasCount(2, h.Registrar.Lookup("201"));
        Assert.AreEqual(200, (await h.RegisterWithAuthAsync(Contact, expires: "0")).StatusCode);
        Assert.HasCount(1, h.Registrar.Lookup("201"));
        Assert.AreEqual(200, (await h.RegisterWithAuthAsync("*", expires: "0")).StatusCode);
        Assert.IsEmpty(h.Registrar.Lookup("201"));
    }

    [TestMethod]
    [DataRow("-1", DisplayName = "負の値")]
    [DataRow("abc", DisplayName = "数でない")]
    public async Task 読めないExpiresは400で断る(string expires)
    {
        await using var h = new Harness();
        Assert.AreEqual(400, (await h.RegisterWithAuthAsync(Contact, expires: expires)).StatusCode);
        Assert.AreEqual(400, (await h.RegisterWithAuthAsync(Contact + ";expires=" + expires)).StatusCode);
        Assert.IsEmpty(h.Registrar.Lookup("201"));
    }

    [TestMethod]
    public async Task 短すぎる登録は423で断る()
    {
        await using var h = new Harness();
        var brief = await h.RegisterWithAuthAsync(Contact, expires: "30");
        Assert.AreEqual(423, brief.StatusCode);
        Assert.AreEqual("60", brief.Headers.Get("Min-Expires"));
    }

    [TestMethod]
    public async Task 証明書の内線と違う内線は登録できない()
    {
        await using var h = new Harness();
        // 202 のパスワードは正しいが、証明書は 201
        Assert.AreEqual(403, (await h.RegisterWithAuthAsync("<sip:202@10.0.0.2>", "pw-202", user: "202")).StatusCode);
        Assert.IsEmpty(h.Registrar.Lookup("202"));
    }

    [TestMethod]
    public async Task 古いnonceはstaleで問い直す()
    {
        await using var h = new Harness();
        var challenge = await h.RegisterAsync(Contact);
        var auth = DigestClient.Answer(challenge.Headers.Get("WWW-Authenticate")!, "201", "pw-201", "REGISTER", "sip:koukan.test");
        h.Time.Now += TimeSpan.FromMinutes(6);
        var stale = await h.RegisterAsync(Contact, auth);
        Assert.AreEqual(401, stale.StatusCode);
        Assert.Contains("stale=true", stale.Headers.Get("WWW-Authenticate")!);
        Assert.IsFalse(h.Bans.IsBanned(TestCerts.Shared.Phone201));
    }

    [TestMethod]
    public async Task パスワードを続けて間違えると締め出す()
    {
        await using var h = new Harness();
        for (var i = 0; i < 5; i++)
            Assert.AreEqual(403, (await h.RegisterWithAuthAsync(Contact, "wrong")).StatusCode);
        Assert.IsTrue(h.Bans.IsBanned(TestCerts.Shared.Phone201));
        // 正しいパスワードでも断る
        Assert.AreEqual(403, (await h.RegisterAsync(Contact)).StatusCode);
        h.Time.Now += TimeSpan.FromHours(1.1);
        Assert.IsFalse(h.Bans.IsBanned(TestCerts.Shared.Phone201));
    }

    [TestMethod]
    public async Task 証明書の無い登録は断る()
    {
        await using var h = new Harness();
        h.Transport.Certificate = null;
        Assert.AreEqual(403, (await h.RegisterAsync(Contact)).StatusCode);
    }

    [TestMethod]
    public async Task 起動し直す前のnonceで正しく答えるとstaleで問い直す()
    {
        await using var h = new Harness();
        var before = new SipDigest("koukan", h.Time).Challenge(stale: false);
        var stale = await h.RegisterAsync(Contact, DigestClient.Answer(before, "201", "pw-201", "REGISTER", "sip:koukan.test"));
        Assert.AreEqual(401, stale.StatusCode);
        Assert.Contains("stale=true", stale.Headers.Get("WWW-Authenticate")!);
        // 答えが違えば数える
        Assert.AreEqual(403, (await h.RegisterAsync(Contact, DigestClient.Answer(before, "201", "wrong", "REGISTER", "sip:koukan.test"))).StatusCode);
    }
}
