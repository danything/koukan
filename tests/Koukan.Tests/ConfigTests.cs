namespace Koukan.Tests;

[TestClass]
public sealed class ConfigTests
{
    static readonly Dictionary<string, string> Full = new()
    {
        ["PUBLIC_URL"] = "https://koukan.example/",
        ["OIDC_ISSUER"] = "https://login.example/tenant/v2.0/",
        ["OIDC_CLIENT_ID"] = "client",
        ["OIDC_CLIENT_SECRET"] = "secret",
    };

    [TestMethod]
    public void 既定の値で読む()
    {
        var config = Config.From(Full.GetValueOrDefault);
        Assert.AreEqual("http://0.0.0.0:8080", config.Urls);
        Assert.AreEqual("https://koukan.example", config.Origin);
        Assert.AreEqual("data/koukan.db", config.DbPath);
        Assert.AreEqual("https://login.example/tenant/v2.0", config.Oidc.Issuer);
        Assert.AreEqual("user", config.Oidc.Role);
        Assert.IsNull(config.Ari);
        CollectionAssertSequence(["PJSIP/201", "PJSIP/202", "PJSIP/203", "PJSIP/204"], config.Calls.Extensions);
        Assert.AreEqual(TimeSpan.FromSeconds(20), config.Calls.RingTimeout);
    }

    [TestMethod]
    [DataRow("PUBLIC_URL")]
    [DataRow("OIDC_ISSUER")]
    [DataRow("OIDC_CLIENT_SECRET")]
    public void 足りなければ起動しない(string name)
    {
        var env = new Dictionary<string, string>(Full) { [name] = "" };
        var e = Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
        Assert.Contains(name, e.Message);
    }

    [TestMethod]
    [DataRow("ftp://koukan.example")]
    [DataRow("https://koukan.example/sub")]
    public void PUBLIC_URLはパスの無いhttpかhttpsだけ(string url)
    {
        var env = new Dictionary<string, string>(Full) { ["PUBLIC_URL"] = url };
        Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
    }

    static void CollectionAssertSequence(string[] expected, IReadOnlyList<string> actual) => Assert.AreEqual(string.Join(",", expected), string.Join(",", actual));

    [TestMethod]
    public void ARIはURLとユーザーとパスワードを揃える()
    {
        var env = new Dictionary<string, string>(Full) { ["ARI_URL"] = "http://127.0.0.1:8088", ["ARI_USER"] = "koukan", ["EXTENSIONS"] = "201, 203", ["RING_SECONDS"] = "10" };
        Assert.Contains("ARI_PASSWORD", Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault)).Message);
        env["ARI_PASSWORD"] = "p";
        var config = Config.From(env.GetValueOrDefault);
        Assert.AreEqual("http://127.0.0.1:8088/", config.Ari!.Url.ToString());
        Assert.AreEqual("koukan", config.Ari.App);
        CollectionAssertSequence(["PJSIP/201", "PJSIP/203"], config.Calls.Extensions);
        Assert.AreEqual(TimeSpan.FromSeconds(10), config.Calls.RingTimeout);
        env["RING_SECONDS"] = "0";
        Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
    }
}
