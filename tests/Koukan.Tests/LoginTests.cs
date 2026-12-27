using System.Net;
using Koukan.Push;
using Microsoft.Extensions.DependencyInjection;

namespace Koukan.Tests;

/// <summary>ログインの流れを、偽の IdP を相手に通す</summary>
[TestClass]
public sealed class LoginTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task healthzと静的ファイルはログインしなくても読める()
    {
        await using var host = await AppHost.StartAsync(Ct);
        var health = await host.Http.GetAsync("/healthz", Ct);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        var css = await host.Http.GetAsync("/app.css", Ct);
        Assert.AreEqual(HttpStatusCode.OK, css.StatusCode);
    }

    [TestMethod]
    public async Task ログインしていなければIdPへ送る()
    {
        await using var host = await AppHost.StartAsync(Ct);
        foreach (var path in new[] { "/", "/no-such-page" })
        {
            var res = await host.Http.GetAsync(path, Ct);
            Assert.AreEqual(HttpStatusCode.Found, res.StatusCode, path);
            var location = res.Headers.Location!.ToString();
            Assert.StartsWith($"{host.Idp.Issuer}/authorize?", location);
            // 戻り先は PUBLIC_URL から組む
            Assert.Contains(Uri.EscapeDataString($"{host.Url}/login/callback"), location);
            Assert.Contains("code_challenge=", location);
        }
        // 画面のスクリプト (fetch) が送る FAX は 401
        using var req = new HttpRequestMessage(HttpMethod.Post, "/fax/send") { Content = new MultipartFormDataContent() };
        req.Headers.Add("Origin", host.Url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Http.SendAsync(req, Ct)).StatusCode);
    }

    [TestMethod]
    public async Task 起動したら誰も開かなくてもIdPの設定を取っておく()
    {
        await using var host = await AppHost.StartAsync(Ct);
        await host.Idp.Read.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [TestMethod]
    public async Task ロールのある人はログインして設定を開きログアウトできる()
    {
        await using var host = await AppHost.StartAsync(Ct);
        var home = await host.FollowAsync("/", Ct);
        Assert.AreEqual(HttpStatusCode.OK, home.StatusCode);
        Assert.AreEqual("frame-ancestors 'none'", home.Headers.GetValues("Content-Security-Policy").Single().Split("; ")[1]);
        // htmx で移るのは履歴と留守電だけ
        var html = await home.Content.ReadAsStringAsync(Ct);
        Assert.Contains("<body hx-boost:inherited=\"swap:innerMorph\"", html);
        Assert.Contains("href=\"/fax\" hx-boost=\"false\"", html);
        Assert.Contains("<body hx-boost:inherited=\"false\"", await host.Http.GetStringAsync("/settings", Ct));
        // 履歴と留守電は 30 秒だけ持たせ、クッキーが替わると使わせない
        Assert.IsNull((await host.Http.GetAsync("/fax", Ct)).Headers.CacheControl);
        Assert.AreEqual(TimeSpan.FromSeconds(30), home.Headers.CacheControl!.MaxAge);
        Assert.Contains("Cookie", home.Headers.Vary);
        // 版が変わると URL も変わる
        Assert.MatchesRegex(@"href=""/app\.[a-z0-9]+\.css""", html);
        // 日本語は &#x..; にしない
        Assert.Contains("<span>テスト 太郎</span>", await host.Http.GetStringAsync("/settings", Ct));

        var logout = new HttpRequestMessage(HttpMethod.Post, "/logout");
        logout.Headers.Add("Origin", host.Url);
        var res = await host.Http.SendAsync(logout, Ct);
        Assert.AreEqual(HttpStatusCode.Found, res.StatusCode);
        Assert.AreEqual("\"cache\"", res.Headers.GetValues("Clear-Site-Data").Single());
        Assert.AreEqual(HttpStatusCode.Found, (await host.Http.GetAsync("/", Ct)).StatusCode);
    }

    [TestMethod]
    public async Task htmxの入れ替えでは済まないときは開き直させる()
    {
        await using var host = await AppHost.StartAsync(Ct);
        async Task<string?> ReopenAsync(string path, string version)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("HX-Request", "true");
            req.Headers.TryAddWithoutValidation("HX-Version", version);
            var res = await host.Http.SendAsync(req, Ct);
            Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, path);
            return res.Headers.TryGetValues("HX-Redirect", out var to) ? to.Single() : null;
        }
        // IdP への転送は、戻ったときに使い回させない
        Assert.IsTrue((await host.Http.GetAsync("/", Ct)).Headers.CacheControl!.NoStore);
        // ログインが切れた (IdP への転送は返さない)
        Assert.AreEqual($"{host.Url}/voicemail", await ReopenAsync("/voicemail", Assets.Version));
        await host.FollowAsync("/", Ct);
        Assert.IsNull(await ReopenAsync("/voicemail", Assets.Version));
        // 画面のスクリプトが古い
        Assert.AreEqual($"{host.Url}/voicemail", await ReopenAsync("/voicemail", "old"));
    }

    /// <summary>進められる時計 (クッキーの期限)</summary>
    sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
    }

    [TestMethod]
    public async Task ログインはPWAを閉じても1日残る()
    {
        await using var host = await AppHost.StartAsync(Ct);
        var authorize = await host.Http.GetAsync((await host.Http.GetAsync("/", Ct)).Headers.Location, Ct);
        var callback = await host.Http.GetAsync(authorize.Headers.Location, Ct);
        // expires が無いクッキーは、閉じると消える
        Assert.Contains("; expires=", callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("koukan=", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ログインは1日で切れIdPでロールを確かめ直す()
    {
        var clock = new Clock();
        await using var host = await AppHost.StartAsync(Ct, configure: b => b.Services.AddSingleton<TimeProvider>(clock));
        await host.FollowAsync("/", Ct);
        // 使っていても延ばさない
        clock.Ahead = TimeSpan.FromHours(23);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Http.GetAsync("/", Ct)).StatusCode);
        clock.Ahead = TimeSpan.FromHours(25);
        Assert.AreEqual(HttpStatusCode.Found, (await host.Http.GetAsync("/", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.FollowAsync("/", Ct)).StatusCode);
    }

    [TestMethod]
    public async Task ロールを外された人の購読は消す()
    {
        await using var host = await AppHost.StartAsync(Ct);
        var store = host.App.Services.GetRequiredService<PushStore>();
        store.Save(new Subscription { Endpoint = "https://push.example/1" }, "user-1");
        store.Save(new Subscription { Endpoint = "https://push.example/2" }, "user-2");
        host.Idp.Roles = [];
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.FollowAsync("/", Ct)).StatusCode);
        Assert.AreEqual("https://push.example/2", store.All().Single().Endpoint);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false, DisplayName = "クッキーが切れた後")]
    public async Task ログアウトした端末の購読は消す(bool loggedIn)
    {
        await using var host = await AppHost.StartAsync(Ct);
        if (loggedIn) await host.FollowAsync("/", Ct);
        var store = host.App.Services.GetRequiredService<PushStore>();
        store.Save(new Subscription { Endpoint = "https://push.example/this" }, "user-1");
        store.Save(new Subscription { Endpoint = "https://push.example/other" }, "user-1");
        var logout = new HttpRequestMessage(HttpMethod.Post, "/logout") { Content = new FormUrlEncodedContent([new("endpoint", "https://push.example/this")]) };
        logout.Headers.Add("Origin", host.Url);
        Assert.AreEqual("/logged-out", (await host.Http.SendAsync(logout, Ct)).Headers.Location!.ToString());
        Assert.AreEqual("https://push.example/other", store.All().Single().Endpoint);
    }

    [TestMethod]
    public async Task ロールの無い人と署名の無いトークンは断る()
    {
        await using var host = await AppHost.StartAsync(Ct);
        host.Idp.Roles = ["other"];
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.FollowAsync("/", Ct)).StatusCode);

        host.Idp.Roles = ["user"];
        host.Idp.Unsigned = true;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.FollowAsync("/", Ct)).StatusCode);
    }

    [TestMethod]
    [DataRow("https://evil.example", null)]
    [DataRow(null, "cross-site")]
    [DataRow(null, null)]
    public async Task 他所からのPOSTは断る(string? origin, string? fetchSite)
    {
        await using var host = await AppHost.StartAsync(Ct);
        var req = new HttpRequestMessage(HttpMethod.Post, "/logout");
        if (origin is not null) req.Headers.Add("Origin", origin);
        if (fetchSite is not null) req.Headers.Add("Sec-Fetch-Site", fetchSite);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Http.SendAsync(req, Ct)).StatusCode);
    }
}
