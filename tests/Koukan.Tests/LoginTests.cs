using System.Net;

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
    public async Task ロールのある人はログインしてホームを開きログアウトできる()
    {
        await using var host = await AppHost.StartAsync(Ct);
        var home = await host.FollowAsync("/", Ct);
        Assert.AreEqual(HttpStatusCode.OK, home.StatusCode);
        var html = await home.Content.ReadAsStringAsync(Ct);
        // 日本語は &#x..; にしない
        Assert.Contains("<span class=\"muted\">テスト 太郎</span>", html);
        Assert.AreEqual("frame-ancestors 'none'", home.Headers.GetValues("Content-Security-Policy").Single().Split("; ")[1]);

        var logout = new HttpRequestMessage(HttpMethod.Post, "/logout");
        logout.Headers.Add("Origin", host.Url);
        var res = await host.Http.SendAsync(logout, Ct);
        Assert.AreEqual(HttpStatusCode.Found, res.StatusCode);
        Assert.AreEqual(HttpStatusCode.Found, (await host.Http.GetAsync("/", Ct)).StatusCode);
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
