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
        CollectionAssertSequence(["PJSIP/201@koukan", "PJSIP/202@koukan", "PJSIP/203@koukan", "PJSIP/204@koukan"], config.Calls.Extensions);
        Assert.IsNull(config.Phones);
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
        Assert.Contains("SIP_ADDRESS", Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault)).Message);
        env["SIP_ADDRESS"] = "192.168.1.5";
        var config = Config.From(env.GetValueOrDefault);
        Assert.AreEqual("http://127.0.0.1:8088/", config.Ari!.Url.ToString());
        Assert.AreEqual("koukan", config.Ari.App);
        CollectionAssertSequence(["PJSIP/201@koukan", "PJSIP/203@koukan"], config.Calls.Extensions);
        Assert.AreEqual("192.168.1.5", config.Phones!.LocalAddress.ToString());
        Assert.AreEqual(TimeSpan.FromSeconds(10), config.Calls.RingTimeout);
        env["RING_SECONDS"] = "0";
        Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
    }

    [TestMethod]
    public void 内線の設定()
    {
        var env = new Dictionary<string, string>(Full) { ["ARI_URL"] = "http://127.0.0.1:8088", ["ARI_USER"] = "koukan", ["ARI_PASSWORD"] = "p", ["SIP_ADDRESS"] = "192.168.1.5" };
        var phones = Config.From(env.GetValueOrDefault).Phones!;
        Assert.AreEqual("192.168.1.5", phones.LocalAddress.ToString());
        Assert.IsNull(phones.ExternalAddress);
        Assert.AreEqual((10000, 10039), phones.RtpPorts);
        Assert.AreEqual("201,202,203,204", string.Join(",", phones.Extensions));
        env["SIP_EXTERNAL_ADDRESS"] = "203.0.113.10";
        env["RTP_PORTS"] = "20000-20009";
        phones = Config.From(env.GetValueOrDefault).Phones!;
        Assert.AreEqual("203.0.113.10", phones.ExternalAddress!.ToString());
        Assert.AreEqual((20000, 20009), phones.RtpPorts);
        foreach (var (name, value) in new[] { ("RTP_PORTS", "10001-10039"), ("RTP_PORTS", "10000"), ("RTP_PORTS", "10000-10001"), ("SIP_ADDRESS", "koukan.local"), ("EXTENSIONS", "201,abc") })
        {
            var bad = new Dictionary<string, string>(env) { [name] = value };
            Assert.Contains(name, Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(bad.GetValueOrDefault)).Message);
        }
    }
}
