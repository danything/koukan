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
}
